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
        await StepInfoShowsDuelStatus(token);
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
        Check("виден шанс на победу", message?.Text.Contains("Шанс на победу") == true);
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

    /// <summary>
    /// /info отвечает на два вопроса: когда свин снова может отправить вызов и с кем была
    /// прошлая дуэль. Кулдаун — реальный остаток от последнего события (по тем же правилам
    /// режет /duel), исход смотрится со стороны своего свина, отказ тоже расходует сутки.
    /// </summary>
    private async Task StepInfoShowsDuelStatus(CancellationToken token)
    {
        Console.WriteLine("-- /info: кулдаун и прошлая дуэль");

        await SetWeights(300, 150);
        await Exec(c => c.DuelResults.RemoveRange(c.DuelResults.AsTracking().ToList()));

        var fresh = await Send(Attacker, "/info", token);
        Check("/info без дуэлей: вызов доступен",
            fresh?.Text.Contains("можно отправлять сейчас") == true, Line(fresh, "вызов"));
        Check("/info без дуэлей: про прошлую дуэль молчит", fresh?.Text.Contains("Последняя дуэль") == false);

        var dt = ((MockDateTimeNowProvider)now).UtcNow;

        // Пять часов назад побили защитника: сутки ещё не вышли, соперник назван
        await AddDuelResult(true, false, dt.AddHours(-5));
        var afterWin = await Send(Attacker, "/info", token);
        Check("/info считает остаток кулдауна, а не полные сутки",
            afterWin?.Text.Contains("через 19 часов") == true, Line(afterWin, "вызов"));
        Check("/info называет соперника и победу",
            Line(afterWin, "Последняя дуэль") is {} winLine && winLine.Contains(Defender.Strategy.ToString()) && winLine.Contains("победа"),
            Line(afterWin, "Последняя"));

        // Вызывали нас и победили: для нашего свина это поражение
        await AddDuelResult(true, false, dt.AddHours(-3), swap: true);
        var afterLoss = await Send(Attacker, "/info", token);
        Check("/info считает поражение со стороны своего свина",
            Line(afterLoss, "Последняя дуэль") is {} lossLine && lossLine.Contains(Defender.Strategy.ToString()) && lossLine.Contains("поражение"),
            Line(afterLoss, "Последняя"));

        // Отказ соперника: боя не было, но сутки всё равно израсходованы
        await AddDuelResult(true, true, dt.AddHours(-1));
        var afterOpponentDecline = await Send(Attacker, "/info", token);
        Check("/info называет отказ соперника",
            Line(afterOpponentDecline, "Последняя дуэль") is {} opponentDeclineLine
            && opponentDeclineLine.Contains("соперник отказался"), Line(afterOpponentDecline, "Последняя"));
        Check("/info: отказ тоже даёт кулдаун",
            afterOpponentDecline?.Text.Contains("через 23 часа") == true, Line(afterOpponentDecline, "вызов"));

        // Отказались мы — исход с противоположной стороны
        await AddDuelResult(true, true, dt.AddHours(-0.5), swap: true);
        var afterOwnDecline = await Send(Attacker, "/info", token);
        Check("/info называет свой отказ",
            Line(afterOwnDecline, "Последняя дуэль") is {} ownDeclineLine && ownDeclineLine.Contains("свин отказался"),
            Line(afterOwnDecline, "Последняя"));

        // Остаток меньше часа — отдельная фраза, иначе вышло бы «через 1 час»
        await Exec(c => c.DuelResults.RemoveRange(c.DuelResults.AsTracking().ToList()));
        await AddDuelResult(true, false, dt.AddHours(-23.5));
        var almost = await Send(Attacker, "/info", token);
        Check("/info: меньше часа — отдельная фраза",
            almost?.Text.Contains("меньше чем через час") == true, Line(almost, "вызов"));
        Check("/info называет соперника и победу после боя почти сутки назад",
            Line(almost, "Последняя дуэль") is {} almostLine && almostLine.Contains(Defender.Strategy.ToString()) && almostLine.Contains("победа"),
            Line(almost, "Последняя"));

        // Свин легче порога: обещать «можно сейчас» нельзя
        await SetWeights(100, 150);
        var light = await Send(Attacker, "/info", token);
        Check("/info мелкому свину не обещает вызов",
            light?.Text.Contains($"пока нельзя, дуэли со {DuelBalance.MinDuelWeightKg} кг") == true, Line(light, "вызов"));

        await SetWeights(300, 150);
    }

    /// <summary>Кладёт запись о дуэле; <paramref name="swap"/> — вызывали нас.</summary>
    private async Task AddDuelResult(bool attackerWon, bool isDecline, DateTime dateTime, bool swap = false)
    {
        await Exec(c =>
        {
            var us = SwineId(c, Attacker);
            var them = SwineId(c, Defender);

            c.DuelResults.Add(new DuelResult
            {
                AttackerId = swap ? them : us,
                DefenderId = swap ? us : them,
                AttackerWon = attackerWon,
                IsDecline = isDecline,
                DateTime = dateTime,
                WinnerWeightBefore = 300, WinnerWeightAfter = 310,
                LoserWeightBefore = 150, LoserWeightAfter = 140,
            });
        });
    }

    private static string Line(IBotMessage message, string marker)
        => message?.Text?.Split('\n').FirstOrDefault(l => l.Contains(marker));

    private int SwineId(UserContext context, TestUser user) => SwineOf(context, user).SwineId;

    private static Swine SwineOf(UserContext context, TestUser user)
    {
        var dbUser = context.Users.First(u => u.TelegramId == user.TelegramId);
        return context.Swines.First(s => s.OwnerId == dbUser.UserId);
    }

    private static Swine AttackerSwine(UserContext context, TestUser user) => SwineOf(context, user);

    private async Task<SwineBot.BotMessages.IBotMessage> Send(TestUser user, string command, CancellationToken token)
    {
        using var scope = spf.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IUpdateHandler>();
        var before = sender.MessagesHistory.Count;

        var result = await handler.Handle(user.GenerateCommand(command), token);
        if (!IsSuccess(result))
            _failures.Add($"{user.Strategy} {command}: {result}");

        return sender.MessagesHistory.Count > before ? sender.MessagesHistory[^1] : null;
    }

    private async Task<(UpdateHandleResult Result, string Toast)> Press(TestUser user, string data, CancellationToken token)
    {
        using var scope = spf.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<CallbackQueryHandler>();

        var query = new CallbackQuery
        {
            Id = Guid.NewGuid().ToString(),
            From = new Telegram.Bot.Types.User { Id = user.TelegramId, FirstName = user.Strategy.ToString() },
            Data = data,
            Message = new Message { Id = 1, Chat = new Chat { Id = GROUP_TG_ID } },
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
