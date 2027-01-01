using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwineBot;
using SwineBot.Actions.Commands.Duel;
using SwineBot.BotMessages;
using SwineBot.BotMessages.Duels;
using SwineBot.Model;
using SwineBot.Updates;
using SwineBot.Utils;
using Telegram.Bot.Types;

namespace SwineTests;

/// <summary>
/// Проверки дуэлей «по шагам»: один атакующий, один защитник, всё предсказуемо.
/// Идут на чистой базе перед длинной симуляцией.
/// </summary>
public class DuelScenarios(IServiceScopeFactory spf, MockBotMessageSender sender, MockCallbackQueryAnswerer answerer,
    MockMessageEditor editor, IDateTimeNowProvider now, IReadOnlyList<TestUser> users)
{
    private const long GROUP_TG_ID = TestUser.GroupTelegramId;

    private readonly List<string> _failures = [];

    private TestUser Attacker => users[0];
    private TestUser Defender => users[1];

    // Свежая пара для приватной дуэли: у этих свинов ещё не было ни одного боя,
    // поэтому ачивки за дуэль на ней выпадают гарантированно
    private TestUser FreshAttacker => users[2];
    private TestUser FreshDefender => users[3];

    public async Task<IReadOnlyList<string>> Run(CancellationToken token)
    {
        Console.WriteLine();
        Console.WriteLine("=== Duel scenarios ===");

        CheckDuelMath();

        await Send(Attacker, "/feed", token);
        await Send(Defender, "/feed", token);

        await StepWeightBan(token);
        await StepRequest(token);
        await StepDuelBlockedButFeedingAllowed(token);
        await StepAttackerCannotAnswer(token);
        await StepAccept(token);
        await StepHistoryCountsDuels(token);
        await StepCooldown(token);
        await StepDeclineTakesSlaughterBonus(token);
        await StepIgnoredRequestIsDecline(token);
        await StepExpiredCallSendsMessage(token);
        await StepSlaughterUnderRequestIsDecline(token);
        await StepInfoDoesNotCountDeclines(token);
        await StepPrivateRequestGoesToPrivateChat(token);
        await StepPrivateCancelEditsPrivateChat(token);
        await StepPrivateRequestFallsBackToGroup(token);
        await StepPrivateAchievementsGoToPrivateChannels(token);
        await StepIgnoredCallAchievementIsAnnouncedImmediately(token);
        await StepMultiplierDecay(token);
        await StepSlaughterNeverLowersMultiplier(token);

        return _failures;
    }

    private void CheckDuelMath()
    {
        Console.WriteLine("-- формулы");

        // v3: шанс — сжатая доля веса + слава. Источник бонуса (возраст/забои) выключаем,
        // чтобы проверки не зависели от флагов запуска
        var savedSource = DuelBalance.ChanceSource;
        DuelBalance.ChanceSource = DuelChanceSource.None;

        try
        {
            Check("равные веса: 45% у защитника (инициатива у атакующего)", DuelResolution.GetDefenderWinChance(500, 500) == 45,
                DuelResolution.GetDefenderWinChance(500, 500).ToString());
            Check("шанс защитника 100 vs 50 = 35% (масса сжата + инициатива)",
                DuelResolution.GetDefenderWinChance(100, 50) == 35,
                DuelResolution.GetDefenderWinChance(100, 50).ToString());
            Check("шанс защитника 10 vs 90 = 69%, а не 90% (масса сжата)",
                DuelResolution.GetDefenderWinChance(10, 90) == 69,
                DuelResolution.GetDefenderWinChance(10, 90).ToString());
            Check("у апсета есть шанс: 15% веса дают больше 25% на победу",
                DuelResolution.GetDefenderWinChance(15, 85) < 80,
                DuelResolution.GetDefenderWinChance(15, 85).ToString());

            var gloryThree = new DuelCombatStats(0, 0, 0, 3);
            Check("слава +3 у защитника добавляет 6 п.п.",
                DuelResolution.GetDefenderWinChance(100, 50, DuelCombatStats.Empty, gloryThree) == 41,
                DuelResolution.GetDefenderWinChance(100, 50, DuelCombatStats.Empty, gloryThree).ToString());
            Check("слава не пробивает верхний кап шанса",
                DuelResolution.GetDefenderWinChance(10, 900, DuelCombatStats.Empty, new DuelCombatStats(0, 0, 0, 5))
                <= DuelBalance.MaxWinChance);

            Check("ставка — 5% от более лёгкого: 100 vs 50 → 2 кг",
                DuelResolution.GetStakeKg(100, 50) == 2, DuelResolution.GetStakeKg(100, 50).ToString());
            Check("ставка не зависит от толстяка: 4000 vs 25000 → 200 кг",
                DuelResolution.GetStakeKg(4000, 25000) == 200, DuelResolution.GetStakeKg(4000, 25000).ToString());
            Check("ставка не меньше 1 кг", DuelResolution.GetStakeKg(1, 4) == 1);

            Check("весового штрафа за отказ нет", DuelResolution.GetDeclineFeeKg(150, 7901) == 0);

            var defenderWins = DuelResolution.Resolve(100, 50, 0.10);
            Check("бросок 0.10 — побеждает защитник", !defenderWins.AttackerWon);
            Check("защитник 50 -> 52, атакующий 100 -> 98 (ставка от лёгкого)",
                defenderWins.WinnerWeightAfter == 52 && defenderWins.LoserWeightAfter == 98,
                $"{defenderWins.WinnerWeightBefore}->{defenderWins.WinnerWeightAfter}, {defenderWins.LoserWeightBefore}->{defenderWins.LoserWeightAfter}");

            var attackerWins = DuelResolution.Resolve(100, 50, 0.90);
            Check("бросок 0.90 — побеждает атакующий", attackerWins.AttackerWon);
            Check("сумма веса сохраняется",
                attackerWins.WinnerWeightAfter + attackerWins.LoserWeightAfter == 150);

            Check("победа даёт очко славы", DuelResolution.GetGloryReward(true, 100, 50) == 1,
                DuelResolution.GetGloryReward(true, 100, 50).ToString());
            Check("апсет (вдвое легче победил) даёт два очка славы",
                DuelResolution.GetGloryReward(true, 50, 100) == 2,
                DuelResolution.GetGloryReward(true, 50, 100).ToString());
            Check("слава победителя усиливает забранную массу",
                Math.Abs(DuelResolution.GetGloryStakeMultiplier(5) - 1.25) < 0.001,
                DuelResolution.GetGloryStakeMultiplier(5).ToString("F2"));
        }
        finally
        {
            DuelBalance.ChanceSource = savedSource;
        }
    }

    private async Task StepRequest(CancellationToken token)
    {
        Console.WriteLine("-- вызов");

        await SetWeights(300, 150);
        await GiveSlaughters(Defender, 3);

        var message = await Send(Attacker, $"/duel {Defender.TelegramId}", token);
        Check("вызов ушёл с двумя кнопками", message?.Keyboard?.InlineKeyboard?.Sum(r => r.Count()) == 2);
        Check("владелец вызванного свина призван через @",
            message?.Text.Contains($"@{Defender.Strategy}") == true, message?.Text.Split('\n').FirstOrDefault());
        Check("виден шанс на победу", message?.Text.Contains("Ваш шанс на победу") == true);
        Check("видна ставка", message?.Text.Contains("Ставка") == true);
        Check("виден дебафф за отказ", message?.Text.Contains("Отказ") == true,
            message?.Text.Split('\n').FirstOrDefault(l => l.Contains("Отказ")));

        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderBy(dr => dr.RequestId).FirstOrDefaultAsync());
        Check("запрос сохранён с MessageId", request?.MessageId is not null, $"MessageId={request?.MessageId}");
    }

    private async Task StepDuelBlockedButFeedingAllowed(CancellationToken token)
    {
        Console.WriteLine("-- вызов блокирует только дуэли");

        var feed = await Send(Defender, "/feed", token);
        Check("кормление не блокируется", feed?.GetType().Name == "FeedMessage", feed?.GetType().Name);

        var duel = await Send(Defender, $"/duel {Attacker.TelegramId}", token);
        Check("новый вызов блокирован напоминанием", duel?.GetType().Name == "DuelReminderMessage", duel?.GetType().Name);
    }

    private async Task StepAttackerCannotAnswer(CancellationToken token)
    {
        Console.WriteLine("-- чужое нажатие");

        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderBy(dr => dr.RequestId).FirstAsync());
        var (_, toast) = await Press(Attacker, $"accept_{request.RequestId}", token);

        Check("атакующий получил отказ по правам", toast?.Contains("владелец") == true, toast);
        Check("запрос не тронут", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 1);
    }

    private async Task StepAccept(CancellationToken token)
    {
        Console.WriteLine("-- принятие вызова");

        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderBy(dr => dr.RequestId).FirstAsync());
        var (attackerBefore, defenderBefore) = (await Weight(Attacker), await Weight(Defender));

        var messagesBefore = sender.MessagesHistory.Count;
        var (_, toast) = await Press(Defender, $"accept_{request.RequestId}", token);

        var (attackerAfter, defenderAfter) = (await Weight(Attacker), await Weight(Defender));
        Check("тост про исход", toast is "Ваш свин победил!" or "Ваш свин проиграл", toast);
        Check("запрос удалён", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 0);
        Check("суммарный вес сохранён", attackerAfter + defenderAfter == attackerBefore + defenderBefore,
            $"{attackerBefore}+{defenderBefore} -> {attackerAfter}+{defenderAfter}");

        var result = await Db(c => c.DuelResults.AsNoTracking().OrderByDescending(r => r.DuelResultId).FirstAsync());
        Check("результат записан как бой", !result.IsDecline);

        IBotMessage resultMessage = sender.MessagesHistory.Skip(messagesBefore).OfType<DuelResultMessage>().LastOrDefault();
        Check("итог пришёл отдельным сообщением", resultMessage?.Text.Contains("побеждает") == true, resultMessage?.Text);
        Check("сообщение вызова не переписано итогом",
            editor.Edited.All(e => e.MessageId != request.MessageId || e.Text is null),
            string.Join("; ", editor.Edited.Select(e => $"[{e.MessageId}] {e.Text?.Split('\n').FirstOrDefault()}")));
        Check("с вызова сняты кнопки",
            editor.Edited.Any(e => e.MessageId == request.MessageId && e.Text is null && e.Buttons == 0),
            string.Join("; ", editor.Edited.Select(e => $"[{e.MessageId}] buttons={e.Buttons}")));
    }

    /// <summary>
    /// /history рисует вес по кормёжкам, блевам и дуэлям. Дуэли в Feeds/WeightLosses не пишутся,
    /// поэтому в ряд графика они идут по записанным «до/после»: ставка победителю в плюс,
    /// проигравшему в минус. Проверяем сам ряд — на картинке этого не видно.
    /// </summary>
    private async Task StepHistoryCountsDuels(CancellationToken token)
    {
        Console.WriteLine("-- график /history учитывает дуэли");

        var duel = await Db(c => c.DuelResults.AsNoTracking()
            .Where(r => !r.IsDecline)
            .OrderByDescending(r => r.DuelResultId)
            .FirstAsync(token));

        var stake = duel.WinnerWeightAfter - duel.WinnerWeightBefore;
        var winnerId = (duel.AttackerWon ? duel.AttackerId : duel.DefenderId).Value;
        var loserId = (duel.AttackerWon ? duel.DefenderId : duel.AttackerId).Value;

        var winnerPoints = GraphBuilder.CollectChanges(winnerId, [], [], [duel]);
        var loserPoints = GraphBuilder.CollectChanges(loserId, [], [], [duel]);
        var strangerPoints = GraphBuilder.CollectChanges(-1, [], [], [duel]);

        Check("ставка дуэли в плюс победителю на графике",
            winnerPoints.Count == 1 && winnerPoints[0].Amount == stake,
            $"{string.Join(", ", winnerPoints.Select(p => p.Amount))} при ставке {stake}");
        Check("ставка дуэли в минус проигравшему на графике",
            loserPoints.Count == 1 && loserPoints[0].Amount == -stake,
            $"{string.Join(", ", loserPoints.Select(p => p.Amount))} при ставке {stake}");
        Check("чужая дуэль в ряд графика не попадает", strangerPoints.Count == 0,
            $"{strangerPoints.Count} точек");

        // Отказ в v3 весового штрафа не несёт: «до/после» равные, ряд не должен прыгать
        var decline = new DuelResult
        {
            AttackerId = 1, DefenderId = 2, AttackerWon = true, IsDecline = true,
            DateTime = duel.DateTime,
            WinnerWeightBefore = 100, WinnerWeightAfter = 100,
            LoserWeightBefore = 200, LoserWeightAfter = 200,
        };
        var declinePoints = GraphBuilder.CollectChanges(2, [], [], [decline]);
        Check("отказ не сдвигает вес на графике",
            declinePoints.Count == 1 && declinePoints[0].Amount == 0,
            string.Join(", ", declinePoints.Select(p => p.Amount)));

        // Ряд идёт по времени, иначе линия рисует вес задом наперёд
        var laterDuel = new DuelResult
        {
            AttackerId = 5, DefenderId = 6, AttackerWon = true, DateTime = duel.DateTime.AddHours(2),
            WinnerWeightBefore = 50, WinnerWeightAfter = 55, LoserWeightBefore = 60, LoserWeightAfter = 55,
        };
        var feed = new Feed { SwineId = 5, DateTime = duel.DateTime.AddHours(1), Amount = 7 };

        var ordered = GraphBuilder.CollectChanges(5, [feed], [], [laterDuel]);
        Check("ряд графика идёт по времени: кормёжка, потом дуэль",
            ordered.Count == 2 && ordered[0].Amount == 7 && ordered[1].Amount == 5,
            string.Join(", ", ordered.Select(p => $"{p.DateTime:HH:mm} {p.Amount:+0;-0}")));
    }

    private async Task StepCooldown(CancellationToken token)
    {
        Console.WriteLine("-- кулдаун");

        var attackerMessage = await Send(Attacker, $"/duel {Defender.TelegramId}", token);
        Check("атакующий на кулдауне", attackerMessage?.GetType().Name == "TooSoonToDuelMessage", attackerMessage?.GetType().Name);
    }

    private async Task StepDeclineTakesSlaughterBonus(CancellationToken token)
    {
        Console.WriteLine("-- отказ применяет дебафф");

        Advance(73); // 72 часа + час: сбрасывает парный лимит, кулдаун и защиту проигравшего
        await SetWeights(300, 150);
        await Send(Attacker, $"/duel {Defender.TelegramId}", token);

        var request = await Db(c => c.DuelRequests.AsNoTracking().FirstAsync());
        var gloryBefore = await Db(c => Task.FromResult(SwineOf(c, Defender).Glory));
        var declinesBefore = await Db(c => Task.FromResult(SwineOf(c, Defender).Declines));

        var messagesBefore = sender.MessagesHistory.Count;
        var (_, toast) = await Press(Defender, $"decline_{request.RequestId}", token);

        var declinesAfter = await Db(c => Task.FromResult(SwineOf(c, Defender).Declines));
        var gloryAfter = await Db(c => Task.FromResult(SwineOf(c, Defender).Glory));
        var stealUntil = await Db(c => Task.FromResult(SwineOf(c, Defender).FeedStealUntil));

        Check("тост про отказ", toast?.Contains("Вызов отклонён") == true, toast);

        if (DuelBalance.GloryEnabled && gloryBefore > 0)
        {
            Check("свин расплатился очком славы", gloryAfter == gloryBefore - 1 && declinesAfter == declinesBefore,
                $"слава {gloryBefore}->{gloryAfter}, отказов {declinesBefore}->{declinesAfter}");
        }
        else
        {
            // Дебафф «страх» работает от отрицательной отваги: после отказа она должна уйти в минус
            var debuffApplied = DuelBalance.Debuff switch
            {
                DuelDebuff.FeedSteal => gloryAfter < gloryBefore,
                DuelDebuff.Depreciate => declinesAfter == declinesBefore + 1,
                _ => true,
            };

            Check($"дебафф «{DuelBalance.Debuff}» применён", debuffApplied,
                $"слава {gloryBefore}->{gloryAfter}, declines {declinesBefore}->{declinesAfter}");
        }

        IBotMessage declineMessage = sender.MessagesHistory.Skip(messagesBefore).OfType<DuelResponseMessage>().LastOrDefault();
        Check("отказ пришёл отдельным сообщением",
            declineMessage?.Text.Contains("отказ") == true || declineMessage?.Text.Contains("трусов") == true
            || declineMessage?.Text.Contains("славы") == true,
            declineMessage?.Text);
        Check("сообщение вызова не переписано отказом",
            editor.Edited.All(e => e.MessageId != request.MessageId || e.Text is null),
            string.Join("; ", editor.Edited.Select(e => $"[{e.MessageId}] {e.Text?.Split('\n').FirstOrDefault()}")));
        Check("с вызова сняты кнопки",
            editor.Edited.Any(e => e.MessageId == request.MessageId && e.Text is null && e.Buttons == 0),
            string.Join("; ", editor.Edited.Select(e => $"[{e.MessageId}] buttons={e.Buttons}")));
    }

    /// <summary>
    /// Дуэли доступны только свинам от <see cref="DuelBalance.MinDuelWeightKg"/> кг:
    /// ни сам вызвать, ни быть выбранным оппонентом.
    /// </summary>
    private async Task StepWeightBan(CancellationToken token)
    {
        Console.WriteLine("-- дуэли только от 150 кг");

        await SetWeights(100, 140);

        var own = await Send(Attacker, $"/duel {Defender.TelegramId}", token);
        Check("легче порога не вызывает", own?.GetType().Name == "DuelWeightMessage", own?.GetType().Name);
        Check("в отказе свой свин и его вес",
            own?.Text.Contains("100 кг") == true && own.Text.Contains($"{DuelBalance.MinDuelWeightKg} кг") == true,
            own?.Text);

        await SetWeights(1_000, 140);

        var opponent = await Send(Attacker, $"/duel {Defender.TelegramId}", token);
        Check("лёгкого не выбирают оппонентом", opponent?.GetType().Name == "DuelWeightMessage", opponent?.GetType().Name);
        Check("в отказе назван лёгкий оппонент", opponent?.Text.Contains("140 кг") == true, opponent?.Text);

        var opponents = await Db(c => c.GetOpponents(SwineOf(c, Attacker).OwnerId, SwineOf(c, Attacker).GroupId.Value, now.UtcNow));
        Check("в списке оппонентов нет свинов легче порога",
            opponents.All(o => o.Swine.Weight >= DuelBalance.MinDuelWeightKg),
            string.Join(", ", opponents.Select(o => $"{o.Swine.Name} {o.Swine.Weight} кг")));

        Check("отказы не создают вызов", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 0);
    }

    /// <summary>
    /// Нажатие по кнопке истёкшего вызова: отказ приходит новым сообщением, вызов не переписывается.
    /// </summary>
    private async Task StepExpiredCallSendsMessage(CancellationToken token)
    {
        Console.WriteLine("-- истёкший вызов отвечает отдельным сообщением");

        Advance(73);
        await SetWeights(300, 150);
        await Send(Attacker, $"/duel {Defender.TelegramId}", token);

        var request = await Db(c => c.DuelRequests.AsNoTracking().FirstAsync());
        Advance(DuelRequestExtensions.TTL.TotalHours + 1);

        var messagesBefore = sender.MessagesHistory.Count;
        var (_, toast) = await Press(Defender, $"accept_{request.RequestId}", token);

        IBotMessage expiredMessage = sender.MessagesHistory.Skip(messagesBefore).OfType<DuelResponseMessage>().LastOrDefault();
        Check("истечение пришло отдельным сообщением", expiredMessage?.Text.Contains("истёк") == true, expiredMessage?.Text);
        Check("тост про истечение", toast?.Contains("устарел") == true, toast);
        Check("сообщение вызова не переписано истечением",
            editor.Edited.All(e => e.MessageId != request.MessageId || e.Text is null));
        Check("запрос закрыт", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 0);
    }

    private async Task StepIgnoredRequestIsDecline(CancellationToken token)
    {
        Console.WriteLine("-- игнор дольше TTL (12 ч) = отказ");

        Advance(73); // 72 часа + час: сбрасывает парный лимит, кулдаун и защиту проигравшего
        await Send(Attacker, $"/duel {Defender.TelegramId}", token);

        var declinesBefore = await Db(c => Task.FromResult(SwineOf(c, Defender).Declines));
        var gloryBefore = await Db(c => Task.FromResult(SwineOf(c, Defender).Glory));
        Advance(DuelRequestExtensions.TTL.TotalHours + 1);

        await Send(Attacker, "/feed", token);
        var declinesAfter = await Db(c => Task.FromResult(SwineOf(c, Defender).Declines));
        var gloryAfter = await Db(c => Task.FromResult(SwineOf(c, Defender).Glory));
        var stealUntil = await Db(c => Task.FromResult(SwineOf(c, Defender).FeedStealUntil));

        var paid = declinesAfter > declinesBefore || gloryAfter < gloryBefore || stealUntil is not null;
        Check("истёкший вызов применился как отказ", paid,
            $"Declines {declinesBefore}->{declinesAfter}, слава {gloryBefore}->{gloryAfter}");
        Check("запрос закрыт", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 0);
    }

    private async Task StepSlaughterUnderRequestIsDecline(CancellationToken token)
    {
        Console.WriteLine("-- забой под вызовом = отказ");

        Advance(73); // 72 часа + час: сбрасывает парный лимит, кулдаун и защиту проигравшего
        await GiveSlaughters(Defender, 5);
        var duelMessage = await Send(Attacker, $"/duel {Defender.TelegramId}", token);
        Check("вызов перед забоем создан", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 1,
            duelMessage?.GetType().Name);

        var declinesTotalBefore = await Db(c => c.DuelResults.AsNoTracking().CountAsync(r => r.IsDecline));
        await Send(Defender, "/slaughter yes", token);
        var declinesTotalAfter = await Db(c => c.DuelResults.AsNoTracking().CountAsync(r => r.IsDecline));

        Check("забой закрыл вызов отказом", declinesTotalAfter > declinesTotalBefore,
            $"записей-отказов {declinesTotalBefore} -> {declinesTotalAfter}");
        Check("вызовов не осталось", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 0);
    }

    private async Task StepInfoDoesNotCountDeclines(CancellationToken token)
    {
        Console.WriteLine("-- отказы не попадают в статистику /info");

        await Exec(c => c.DuelResults.RemoveRange(c.DuelResults.AsTracking().ToList()));
        await Exec(c =>
        {
            c.DuelResults.Add(new DuelResult
            {
                AttackerId = SwineId(c, Attacker), DefenderId = SwineId(c, Defender), AttackerWon = true, IsDecline = false,
                DateTime = ((MockDateTimeNowProvider)now).UtcNow,
                WinnerWeightBefore = 100, WinnerWeightAfter = 120, LoserWeightBefore = 50, LoserWeightAfter = 30,
            });
            c.DuelResults.Add(new DuelResult
            {
                AttackerId = SwineId(c, Defender), DefenderId = SwineId(c, Attacker), AttackerWon = true, IsDecline = true,
                DateTime = ((MockDateTimeNowProvider)now).UtcNow,
                WinnerWeightBefore = 50, WinnerWeightAfter = 50, LoserWeightBefore = 120, LoserWeightAfter = 120,
            });
        });

        var winnerInfo = await Send(Attacker, "/info", token);
        Check("у победителя 1 победа и 0 поражений",
            winnerInfo?.Text.Contains("1 победа") == true && winnerInfo.Text.Contains("0 поражений") == true,
            winnerInfo?.Text.Split('\n').FirstOrDefault(l => l.Contains("дуэл")));

        var loserInfo = await Send(Defender, "/info", token);
        Check("у проигравшего 0 побед и 1 поражение",
            loserInfo?.Text.Contains("0 побед") == true && loserInfo.Text.Contains("1 поражение") == true,
            loserInfo?.Text.Split('\n').FirstOrDefault(l => l.Contains("дуэл")));
    }

    /// <summary>Как выглядит доставка в логе провала.</summary>
    private static string Describe(Delivery delivery)
        => delivery is null
            ? "доставки нет"
            : $"{(delivery.IsPrivateChat ? "личка" : "беседа")} {delivery.ChatId} {delivery.Message.GetType().Name}";

    /// <summary>
    /// /duel из лички: вызов адресован сопернику в личку, туда же обоим участникам приходит
    /// итог, а беседа о приватной дуэли не узнаёт (ачивки в беседу — как и раньше).
    /// </summary>
    private async Task StepPrivateRequestGoesToPrivateChat(CancellationToken token)
    {
        Console.WriteLine("-- вызов из лички: запрос и итог в личке");

        Advance(73);
        await SetWeights(300, 150);

        var messagesBefore = sender.MessagesHistory.Count;
        var deliveriesBefore = sender.Deliveries.Count;

        var confirmation = await SendPrivate(Attacker, $"/duel {Defender.TelegramId}", token);

        IBotMessage requestMessage = sender.MessagesHistory.Skip(messagesBefore).OfType<DuelRequestMessage>().LastOrDefault();
        Check("вызов из лички ушёл с двумя кнопками",
            requestMessage?.Keyboard?.InlineKeyboard?.Sum(r => r.Count()) == 2);

        var requestDelivery = sender.Deliveries.Skip(deliveriesBefore).FirstOrDefault(d => d.Message is DuelRequestMessage);
        Check("вызов адресован в личку соперника",
            requestDelivery is { IsPrivateChat: true } && requestDelivery.ChatId == Defender.TelegramId,
            Describe(requestDelivery));
        Check("в беседу вызов не попал",
            sender.Deliveries.Skip(deliveriesBefore)
                .All(d => d.Message is not DuelRequestMessage || d.ChatId != GROUP_TG_ID));
        Check("вызывавшему пришло подтверждение в личку",
            confirmation is DuelRequestSentMessage, confirmation?.GetType().Name);

        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderByDescending(dr => dr.RequestId).FirstAsync());
        Check("запрос запомнил, где висит вызов", request.MessageChatId == Defender.TelegramId,
            $"MessageChatId={request.MessageChatId}");

        // Кнопок в беседе нет: напоминание должно отправлять в личку, а не давать ссылку в беседу
        var reminder = await Send(Defender, "/duel", token);
        Check("напоминание в беседе говорит про личку",
            reminder is DuelReminderMessage && reminder.Text.Contains("в личке с ботом") == true,
            reminder?.Text?.Split('\n').FirstOrDefault());

        var outcomeDeliveriesBefore = sender.Deliveries.Count;
        var (_, toast) = await PressIn(Defender, $"accept_{request.RequestId}", Defender.TelegramId, token);
        Check("кнопку в личке нажали", toast is "Ваш свин победил!" or "Ваш свин проиграл", toast);

        var outcomes = sender.Deliveries.Skip(outcomeDeliveriesBefore).Where(d => d.Message is DuelResultMessage).ToList();
        Check("итог боя пришёл обоим участникам в личку",
            outcomes.Count == 2 && outcomes.All(d => d.IsPrivateChat)
            && outcomes.Select(d => d.ChatId).OrderBy(id => id)
                .SequenceEqual(new[] { Attacker.TelegramId, Defender.TelegramId }.OrderBy(id => id)),
            string.Join(", ", outcomes.Select(Describe)));
        Check("итог приватной дуэли не ушёл в беседу", outcomes.All(d => d.ChatId != GROUP_TG_ID));
        Check("с вызова в личке сняты кнопки",
            editor.Edited.Any(e => e.ChatId == Defender.TelegramId && e.MessageId == request.MessageId && e.Buttons == 0),
            string.Join("; ", editor.Edited.Select(e => $"[{e.ChatId}] {e.MessageId} buttons={e.Buttons}")));
    }

    /// <summary>Отмена вызова из лички правит сообщение там, где оно висит, — в личке соперника.</summary>
    private async Task StepPrivateCancelEditsPrivateChat(CancellationToken token)
    {
        Console.WriteLine("-- отмена вызова из лички");

        Advance(73);
        await SetWeights(300, 150);
        await SendPrivate(Attacker, $"/duel {Defender.TelegramId}", token);

        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderByDescending(dr => dr.RequestId).FirstAsync());
        var cancel = await SendPrivate(Attacker, "/duelcancel", token);

        Check("отмена вызова пришла вызывавшему", cancel is DuelCancelMessage, cancel?.GetType().Name);
        Check("отмена правила сообщение в личке соперника",
            editor.Edited.Any(e => e.ChatId == Defender.TelegramId && e.MessageId == request.MessageId
                                   && e.Text?.Contains("отменён") == true),
            string.Join("; ", editor.Edited.TakeLast(3).Select(e => $"[{e.ChatId}] {e.MessageId} {e.Text}")));
        Check("вызов снят", await Db(c => c.DuelRequests.AsNoTracking().CountAsync()) == 0);
    }

    /// <summary>
    /// Соперник ни разу не открывал чат с ботом: вызов из лички уходит в беседу, как раньше,
    /// и дальше живёт обычной беседной жизнью.
    /// </summary>
    private async Task StepPrivateRequestFallsBackToGroup(CancellationToken token)
    {
        Console.WriteLine("-- вызов из лички: фолбэк в беседу, если личка недоступна");

        Advance(73);
        await SetWeights(300, 150);

        sender.UndeliverableChats.Add(Defender.TelegramId);

        var deliveriesBefore = sender.Deliveries.Count;

        try
        {
            var confirmation = await SendPrivate(Attacker, $"/duel {Defender.TelegramId}", token);

            var requestDelivery = sender.Deliveries.Skip(deliveriesBefore).FirstOrDefault(d => d.Message is DuelRequestMessage);
            Check("недоставленный вызов вернулся в беседу",
                requestDelivery is { IsPrivateChat: false } && requestDelivery.ChatId == GROUP_TG_ID,
                Describe(requestDelivery));
            Check("вызывавшему всё равно пришло подтверждение",
                confirmation is DuelRequestSentMessage, confirmation?.GetType().Name);

            var request = await Db(c => c.DuelRequests.AsNoTracking().OrderByDescending(dr => dr.RequestId).FirstAsync());
            Check("запрос запомнил беседу", request.MessageChatId == GROUP_TG_ID,
                $"MessageChatId={request.MessageChatId}");

            var outcomeDeliveriesBefore = sender.Deliveries.Count;
            var (_, toast) = await Press(Defender, $"accept_{request.RequestId}", token);
            Check("вызов в беседе можно принять", toast is "Ваш свин победил!" or "Ваш свин проиграл", toast);

            var outcomes = sender.Deliveries.Skip(outcomeDeliveriesBefore).Where(d => d.Message is DuelResultMessage).ToList();
            Check("итог ушёл в беседу, как и до этой задачи",
                outcomes.Count == 1 && outcomes[0].ChatId == GROUP_TG_ID && !outcomes[0].IsPrivateChat,
                string.Join(", ", outcomes.Select(Describe)));
        }
        finally
        {
            sender.UndeliverableChats.Clear();
        }
    }

    /// <summary>
    /// Приватная дуэль не показывает беседе ничего: достижения за первый бой свежей пары
    /// приходят каждому владельцу в личку, а в беседу не уходит ни одного сообщения.
    /// </summary>
    private async Task StepPrivateAchievementsGoToPrivateChannels(CancellationToken token)
    {
        Console.WriteLine("-- вызов из лички: достижения тоже в личку");

        Advance(73);
        await Send(FreshAttacker, "/feed", token);
        await Send(FreshDefender, "/feed", token);
        await SetWeights(FreshAttacker, 300, FreshDefender, 150);

        await SendPrivate(FreshAttacker, $"/duel {FreshDefender.TelegramId}", token);

        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderByDescending(dr => dr.RequestId).FirstAsync());

        var deliveriesBefore = sender.Deliveries.Count;
        var (_, toast) = await PressIn(FreshDefender, $"accept_{request.RequestId}", FreshDefender.TelegramId, token);
        Check("кнопку в личке нажали", toast is "Ваш свин победил!" or "Ваш свин проиграл", toast);

        var deliveries = sender.Deliveries.Skip(deliveriesBefore).ToList();
        var achievements = deliveries.Where(d => d.Message is AchievementMessage).ToList();

        Check("ачивки за первый бой выпали обоим участникам",
            achievements.Any(a => a.ChatId == FreshAttacker.TelegramId)
            && achievements.Any(a => a.ChatId == FreshDefender.TelegramId),
            string.Join(", ", deliveries.Select(Describe)));
        Check("ачивки приватной дуэли ушли только в личку своих свинов",
            achievements.Count > 0 && achievements.All(a => a.IsPrivateChat
                && (a.ChatId == FreshAttacker.TelegramId || a.ChatId == FreshDefender.TelegramId)),
            string.Join(", ", achievements.Select(Describe)));
        Check("после принятия приватного вызова в беседу не ушло ни одного сообщения",
            deliveries.All(d => d.ChatId != GROUP_TG_ID),
            string.Join(", ", deliveries.Select(Describe)));
    }

    private int SwineId(UserContext context, TestUser user) => SwineOf(context, user).SwineId;

    /// <summary>
    /// Отказ без сообщения об исходе (вызов проигнорировали до TTL) объявляется сразу:
    /// ачивка «получил отказ» не должна всплывать потом вместе с итогом следующей,
    /// уже согласованной дуэли.
    /// </summary>
    private async Task StepIgnoredCallAchievementIsAnnouncedImmediately(CancellationToken token)
    {
        Console.WriteLine("-- игнор вызова до TTL: ачивка за отказ приходит сразу");

        var caller = users[4];
        var opponent = users[5];

        Advance(73);
        await Send(caller, "/feed", token);
        await Send(opponent, "/feed", token);
        await SetWeights(caller, 300, opponent, 150);

        await SendPrivate(caller, $"/duel {opponent.TelegramId}", token);

        // 13 часов тишины: вызов истекает, первое же сообщение в чате закрывает его отказом
        Advance(13);
        var deliveriesBefore = sender.Deliveries.Count;
        await Send(opponent, "/feed", token);

        var sweepDeliveries = sender.Deliveries.Skip(deliveriesBefore).ToList();
        var sweepAchievements = sweepDeliveries.Where(d => d.Message is AchievementMessage).ToList();
        Check("ачивка за проигнорированный вызов выдана в момент истечения",
            sweepAchievements.Any(d => d.Message.Text.ToString().Contains("Не по зубам")),
            string.Join(", ", sweepDeliveries.Select(d => Describe(d) + " :: " + d.Message.Text)));
        // В том же окне защитник кормился в беседе и мог получить свою ачивку — смотрим только свина вызывавшего
        var callerAchievements = sweepAchievements
            .Where(d => d.Message.Text.ToString().Contains(caller.Strategy.ToString()))
            .ToList();
        Check("ачивка за истёкший приватный вызов ушла вызывавшему в личку",
            callerAchievements.Count > 0
            && callerAchievements.All(d => d.IsPrivateChat && d.ChatId == caller.TelegramId),
            string.Join(", ", sweepAchievements.Select(d => Describe(d) + " :: " + d.Message.Text)));

        // Следующая дуэль с тем же соперником: согласованная, ачивки за отказ в ней уже не будет
        Advance(73);
        // Случайный блёв при /feed выше мог увести защитника ниже дуэльного порога.
        await SetWeights(caller, 300, opponent, DuelBalance.MinDuelWeightKg);
        await SendPrivate(caller, $"/duel {opponent.TelegramId}", token);
        var request = await Db(c => c.DuelRequests.AsNoTracking().OrderByDescending(dr => dr.RequestId).FirstAsync());

        var acceptDeliveriesBefore = sender.Deliveries.Count;
        var (_, toast) = await PressIn(opponent, $"accept_{request.RequestId}", opponent.TelegramId, token);
        Check("кнопку в личке нажали", toast is "Ваш свин победил!" or "Ваш свин проиграл", toast);

        var acceptDeliveries = sender.Deliveries.Skip(acceptDeliveriesBefore).ToList();
        Check("с итогом согласованной дуэли ачивка за отказ не приходит",
            acceptDeliveries.Where(d => d.Message is AchievementMessage)
                .All(d => !d.Message.Text.ToString().Contains("Не по зубам")),
            string.Join(", ", acceptDeliveries.Select(d => Describe(d) + " :: " + d.Message.Text)));
        Check("за согласованную дуэль ачивки пришли в личку, в беседу — ничего",
            acceptDeliveries.All(d => d.ChatId != GROUP_TG_ID)
            && acceptDeliveries.Any(d => d.Message is AchievementMessage),
            string.Join(", ", acceptDeliveries.Select(Describe)));
    }

    private static Swine SwineOf(UserContext context, TestUser user)
    {
        var dbUser = context.Users.First(u => u.TelegramId == user.TelegramId);
        return context.Swines.First(s => s.OwnerId == dbUser.UserId);
    }

    private static Swine AttackerSwine(UserContext context, TestUser user) => SwineOf(context, user);

    private async Task<IBotMessage> Send(TestUser user, string command, CancellationToken token)
    {
        using var scope = spf.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IUpdateHandler>();
        var before = sender.MessagesHistory.Count;

        var result = await handler.Handle(user.GenerateCommand(command), token);
        if (!IsSuccess(result))
            _failures.Add($"{user.Strategy} {command}: {result}");

        return sender.MessagesHistory.Count > before ? sender.MessagesHistory[^1] : null;
    }

    private Task<IBotMessage> SendPrivate(TestUser user, string command, CancellationToken token)
        => SendUpdate(user, user.GeneratePrivateCommand(command), command, token);

    private async Task<IBotMessage> SendUpdate(TestUser user, Telegram.Bot.Types.Update update, string command, CancellationToken token)
    {
        using var scope = spf.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IUpdateHandler>();
        var before = sender.MessagesHistory.Count;

        var result = await handler.Handle(update, token);
        if (!IsSuccess(result))
            _failures.Add($"{user.Strategy} {command}: {result}");

        return sender.MessagesHistory.Count > before ? sender.MessagesHistory[^1] : null;
    }

    private Task<(UpdateHandleResult Result, string Toast)> Press(TestUser user, string data, CancellationToken token)
        => PressIn(user, data, GROUP_TG_ID, token);

    private async Task<(UpdateHandleResult Result, string Toast)> PressIn(TestUser user, string data, long chatId, CancellationToken token)
    {
        using var scope = spf.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<CallbackQueryHandler>();

        var query = new CallbackQuery
        {
            Id = Guid.NewGuid().ToString(),
            From = new Telegram.Bot.Types.User { Id = user.TelegramId, FirstName = user.Strategy.ToString() },
            Data = data,
            Message = new Message { Id = 1, Chat = new Chat { Id = chatId } },
        };

        var answersBefore = answerer.Answers.Count;
        var result = await handler.Handle(query, token);
        var toast = answerer.Answers.Count > answersBefore ? answerer.Answers[^1] : null;
        return (result, toast);
    }

    private static bool IsSuccess(UpdateHandleResult result)
        => result is UpdateHandleResult.MessageOK
            or UpdateHandleResult.InlineQueryOK
            or UpdateHandleResult.CallbackQueryOK
            or UpdateHandleResult.MessageSuccesfulMigration;

    /// <summary>Создаёт защитнику историю забоёв (и slaughter-бонус, который можно отобрать).</summary>
    /// <summary>
    /// Трата множителя роста: выше порога веса — падает, ниже — нет.
    /// Порог берётся от веса самого толстого свина беседы.
    /// </summary>
    private async Task StepMultiplierDecay(CancellationToken token)
    {
        Console.WriteLine("-- трата множителя выше порога");

        Advance(48);
        await SetWeights(10_000, 8_000);
        await GiveSlaughters(Attacker, 6);

        var modifierBefore = await Db(c => c.GetGrowthModifierAsync(SwineOf(c, Attacker)));
        Check("у свина есть запас от забоёв", modifierBefore > 1.0, modifierBefore.ToString("F4"));

        // 8 000 кг при лидере 10 000 — это выше порога (половина веса лидера): кормёжка тратит запас
        await Send(Attacker, "/feed", token);
        var modifierAfterTop = await Db(c => c.GetGrowthModifierAsync(SwineOf(c, Attacker)));
        Check("выше порога множитель тратится", modifierBefore - modifierAfterTop > 1e-4,
            $"{modifierBefore:F4} -> {modifierAfterTop:F4}");

        // 1 000 кг при том же лидере — ниже порога: запас не тронут
        Advance(48);
        await SetWeights(1_000, 10_000);
        await Send(Attacker, "/feed", token);
        var modifierAfterLow = await Db(c => c.GetGrowthModifierAsync(SwineOf(c, Attacker)));
        Check("ниже порога множитель не тратится",
            Math.Abs(modifierAfterLow - modifierAfterTop) < 1e-9,
            $"{modifierAfterTop:F4} -> {modifierAfterLow:F4}");

        // Связь «банк -> бонусная масса»: за кормёжку тратится ровно FuelPerBonusKg
        // на килограмм бонуса, поэтому банк X даёт X / FuelPerBonusKg бонусных килограммов
        Advance(48);
        await SetWeights(8_000, 10_000);
        var fuelBefore = await Db(c => c.GetMultiplierFuelAsync(SwineOf(c, Attacker)));
        var modifier = await Db(c => c.GetGrowthModifierAsync(SwineOf(c, Attacker)));
        var weightBefore = await Weight(Attacker);
        await Send(Attacker, "/feed", token);
        var weightAfter = await Weight(Attacker);
        var fuelAfter = await Db(c => c.GetMultiplierFuelAsync(SwineOf(c, Attacker)));
        var gained = weightAfter - weightBefore;
        var spent = fuelBefore - fuelAfter;
        var bonusImplied = spent / GrowthBalance.FuelPerBonusKg;

        // Проверка не круглая: списанное делится на коэффициент и должно дать бонусную часть,
        // а базовая часть порции по определению не больше 20 кг (MAX_FEED_AMOUNT)
        Check("трата запаса = коэффициент × бонусная масса",
            spent > 0 && bonusImplied > 0 && bonusImplied <= gained && gained - bonusImplied <= 20,
            $"съел {gained} кг, списано {spent:F1}, это {bonusImplied:F1} кг бонуса "
            + $"(база {gained - bonusImplied:F1} при коэффициенте {GrowthBalance.FuelPerBonusKg})");

        Advance(48);
    }

    /// <summary>
    /// Забой не должен понижать множитель: если наследнику досталось бы меньше,
    /// чем было, запас остаётся прежним, а сообщение говорит, что эффекта нет.
    /// </summary>
    private async Task StepSlaughterNeverLowersMultiplier(CancellationToken token)
    {
        Console.WriteLine("-- забой не понижает множитель");

        Advance(48);

        // тощий свин с большим запасом: 0.4·запас + вес < запас
        await SetWeights(50, 10_000);
        var modifierBefore = await Db(c => c.GetGrowthModifierAsync(SwineOf(c, Attacker)));
        var fuelBefore = await Db(c => c.GetMultiplierFuelAsync(SwineOf(c, Attacker)));

        var message = await Send(Attacker, "/slaughter yes", token);

        var modifierAfter = await Db(c => c.GetGrowthModifierAsync(SwineOf(c, Attacker)));
        var fuelAfter = await Db(c => c.GetMultiplierFuelAsync(SwineOf(c, Attacker)));

        Check("множитель не упал после забоя", modifierAfter >= modifierBefore - 1e-9,
            $"{modifierBefore:F4} -> {modifierAfter:F4} (запас {fuelBefore:F0} -> {fuelAfter:F0})");
        Check("запас сохранён", Math.Abs(fuelAfter - fuelBefore) < 1.0,
            $"{fuelBefore:F0} -> {fuelAfter:F0}");
        Check("сообщение: убийство не дало эффекта",
            message?.Text?.Contains("не принесло никакого эффекта") == true,
            message?.Text?.Split('\n').LastOrDefault());

        Advance(48);
    }

    private async Task GiveSlaughters(TestUser user, int count)
    {
        await Exec(c =>
        {
            var swine = SwineOf(c, user);
            for (int i = 0; i < count; ++i)
            {
                c.Slaughters.Add(new Slaughter
                {
                    UserId = swine.OwnerId,
                    GroupId = swine.GroupId,
                    SwineName = $"предок {i}",
                    SwineWeight = 500,
                    DateTime = ((MockDateTimeNowProvider)now).UtcNow.AddDays(-30 - i),
                });
            }
        });
    }

    private async Task SetWeights(int attackerWeight, int defenderWeight)
    {
        await Exec(c =>
        {
            var swines = c.Swines.AsTracking().ToList();
            swines.First(s => s.OwnerId == c.Users.First(u => u.TelegramId == Attacker.TelegramId).UserId).Weight = attackerWeight;
            swines.First(s => s.OwnerId == c.Users.First(u => u.TelegramId == Defender.TelegramId).UserId).Weight = defenderWeight;
        });
    }

    private Task SetWeights(TestUser first, int firstWeight, TestUser second, int secondWeight)
        => Exec(c =>
        {
            var swines = c.Swines.AsTracking().ToList();
            swines.First(s => s.OwnerId == c.Users.First(u => u.TelegramId == first.TelegramId).UserId).Weight = firstWeight;
            swines.First(s => s.OwnerId == c.Users.First(u => u.TelegramId == second.TelegramId).UserId).Weight = secondWeight;
        });

    private async Task<int> Weight(TestUser user)
        => await Db(c => Task.FromResult(SwineOf(c, user).Weight));

    private async Task<T> Db<T>(Func<UserContext, Task<T>> action)
    {
        using var scope = spf.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<UserContext>());
    }

    private async Task Exec(Action<UserContext> action)
    {
        using var scope = spf.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<UserContext>();
        action(context);
        await context.SaveChangesAsync();
    }

    private void Advance(double hours)
        => ((MockDateTimeNowProvider)now).UtcNow = ((MockDateTimeNowProvider)now).UtcNow.AddHours(hours);

    private void Check(string name, bool ok, string details = null)
    {
        Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name}{(details is null ? "" : $"  <- {details}")}");
        if (!ok)
            _failures.Add(name);
    }
}
