using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SwineBot;
using SwineBot.Actions.Commands;
using SwineBot.Actions.Commands.Duel;
using SwineBot.BotMessages;
using SwineBot.BotMessages.Feed;
using SwineBot.Gifts;
using SwineBot.Model;
using SwineBot.Senders;
using SwineBot.Updates;
using SwineBot.Utils;
using TG = Telegram.Bot.Types;
using Update = SwineBot.Updates.Update;

namespace SwineTests;

// Отдельная SQLite: фиксированные ID событий не должны влиять на симуляцию.
public static class GiftScenarios
{
    public static async Task Run(string achievements, CancellationToken token)
    {
        CheckGiftText();
        const long chat = -2027;
        var sender = new MockBotMessageSender();
        var answers = new MockCallbackQueryAnswerer();
        var now = DateTime.UtcNow;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = SwineBot.Program.RegisterServices(new ServiceCollection().AddLogging());
        services.AddSingleton(new Config("12345:test", "gift_test", connection.ConnectionString, achievements));
        services.AddScoped(_ => new UserContext(new DbContextOptionsBuilder<UserContext>().UseSqlite(connection).Options));
        services.AddSingleton<IBotMessageSender>(sender);
        services.AddSingleton<ICallbackQueryAnswerer>(answers);
        services.AddSingleton<IMessageEditor, MockMessageEditor>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<UserContext>();
        await db.Database.MigrateAsync(token);
        db.Groups.Add(new Group { GroupId = 1, TelegramId = chat });
        foreach (var id in new[] { 18, 41, 52, 53 })
        {
            db.Users.Add(new User { UserId = id, TelegramId = id, FirstName = $"Player {id}", Tag = $"player{id}" });
            db.Swines.Add(new Swine { SwineId = id, OwnerId = id, GroupId = 1, Weight = 3000, Name = "Twins" });
            db.Infos.Add(new SwineInfo { SwineId = id });
        }
        foreach (var id in new[] { 6, 18, 19 })
        {
            db.DuelResults.Add(new DuelResult
            {
                DuelResultId = id, AttackerId = id == 19 ? 41 : 18, DefenderId = id == 19 ? 18 : 41,
                GroupId = 1, AttackerWon = id == 19, WinnerWeightBefore = 1000, LoserWeightBefore = 2000,
                WinnerWeightAfter = 1000 + id, LoserWeightAfter = 2000 - id, DateTime = now.AddDays(-22 + id)
            });
        }
        await db.SaveChangesAsync(token);

        var campaign = sp.GetRequiredService<NewYearCampaign>();
        await campaign.SendAsync(chat);
        var message = (await db.NewYearMailings.SingleAsync(token)).MessageId;
        await sp.GetRequiredService<UserContextHelpers>().GetOrAddUser(chat, "Test", 100, "Late", null);
        await campaign.SendAsync(null);
        Check(sender.Deliveries.Count == 1 && db.NewYearGifts.Count() == 4 &&
              sender.Deliveries.Single().Message.Keyboard.InlineKeyboard.Single().Single().Text == "Открыть подарок",
            "повтор рассылки не меняет снимок");

        async Task Open(int owner, int messageId, long chatId = chat)
        {
            using var callback = provider.CreateScope();
            await callback.ServiceProvider.GetRequiredService<CallbackQueryHandler>().Handle(new TG.CallbackQuery
            {
                Id = Guid.NewGuid().ToString(), Data = GiftMessage.Callback,
                Message = new TG.Message { Id = messageId, Chat = new TG.Chat { Id = chatId } },
                From = new TG.User { Id = owner, FirstName = "Test" }
            }, token);
        }
        await Open(100, message);
        await Open(18, message + 1);
        await Open(18, message, -1000);
        Check(sender.Deliveries.Count == 1 && db.NewYearGifts.All(g => g.OpenedAt == null),
            "новичок, чужое сообщение и чужая беседа не получили подарков");

        await Open(41, message);
        Check(sender.Deliveries.Last().Message.Text.Contains(@"Вечный бесштрафный отказ от дуэлей с Twins\."),
            "при выдаче перемирия указано имя вызывающего свина");
        await Open(18, message);
        Check(sender.Deliveries.Last().Message.Text.Contains(@"Отмотка времени назад \+ шанс победы против Twins увеличен на 50% навсегда"),
            "при выдаче реванша указано имя соперника");
        await Open(18, message);
        Check(sender.Deliveries.Count == 3 && answers.Alerts.Last() == "подарок уже выдан" &&
              db.Swines.Single(s => s.SwineId == 18).Weight == 3037 &&
              db.Swines.Single(s => s.SwineId == 41).Weight == 2963 && db.DuelResults.Count() == 3,
            "возвращены две реальные ставки ровно один раз, история сохранена");

        var gifts = db.NewYearGifts.ToList();
        var losses = db.WeightLosses.ToList();
        Check(GraphBuilder.CollectChanges(18, [], losses, [], gifts).Single().Amount == 37 &&
              GraphBuilder.CollectChanges(41, [], losses, [], gifts).Single().Amount == -37 &&
              losses.All(l => !l.IsThrowUp), "возврат виден на обоих графиках и не считается блёвом");

        var stats = sp.GetRequiredService<DuelStatsProvider>();
        var swine = db.Swines.Single(s => s.SwineId == 18);
        var rematch = await stats.GetAsync(swine, now, 41);
        Check(rematch.GiftPercent == 50 && (await stats.GetAsync(swine, now, 52)).GiftPercent == 0 &&
              DuelResolution.GetDefenderWinChance(500, 500, null, rematch) == 68 &&
              DuelResolution.GetDefenderWinChance(500, 500, rematch, null) == 18,
            "реванш работает в обе стороны только с одним соперником");
        var achiev = ActivatorUtilities.CreateInstance<AchievCommand>(sp);
        var messages = await achiev.Execute(new Update("/achiev", 1, 18, 18, chat, false));
        Check(messages.Last().Text.Contains("шанс победы против Twins увеличен на 50%"), "описание реванша в /achiev");

        var truceMessages = await achiev.Execute(new Update("/achiev", 1, 41, 41, chat, false));
        Check(truceMessages.Last().Text.Contains(@"Бесштрафный отказ от дуэлей с Twins\.") &&
              !truceMessages.Last().Text.Contains("Вечный"), "краткое описание перемирия в /achiev");

        var challenger = await db.Swines.AsTracking().SingleAsync(s => s.SwineId == 18, token);
        var rival = await db.Swines.AsTracking().SingleAsync(s => s.SwineId == 41, token);
        challenger.Name = "Свин_реваншист";
        rival.Name = "Боец+1";
        await db.SaveChangesAsync(token);
        var renamed = await achiev.Execute(new Update("/achiev", 1, 41, 41, chat, false));
        Check(renamed.Last().Text.Contains(@"Бесштрафный отказ от дуэлей с Свин\_реваншист\."),
            "перемирие показывает новое имя соперника после переименования");
        var rematchMessages = await achiev.Execute(new Update("/achiev", 1, 18, 18, chat, false));
        Check(rematchMessages.Last().Text.Contains(@"шанс победы против Боец\+1 увеличен на 50%"),
            "реванш показывает новое имя соперника после переименования");

        async Task<string> Decline(int attacker, int defender)
        {
            var request = new DuelRequest { AttackerId = attacker, DefenderId = defender, DateTime = now };
            db.DuelRequests.Add(request);
            await db.SaveChangesAsync(token);
            var result = await DuelDecline.ApplyAsync(db, request, now, "test");
            await db.SaveChangesAsync(token);
            return result;
        }
        Check((await Decline(attacker: 18, defender: 41)).Contains("без штрафа") &&
              (await Decline(attacker: 18, defender: 41)).Contains("без штрафа") &&
              db.Swines.Single(s => s.SwineId == 41).Glory == 0, "защитник может отказываться многократно");
        Check(!(await Decline(attacker: 41, defender: 18)).Contains("без штрафа") &&
              !(await Decline(attacker: 52, defender: 41)).Contains("без штрафа"),
            "перемирие не действует в обратную сторону и при вызове от третьего свина");

        sender.UndeliverableChats.Add(chat);
        try
        {
            await Open(53, message);
            throw new InvalidOperationException("Expected a failed announcement");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("initiate conversation"))
        {
            sender.UndeliverableChats.Remove(chat);
        }
        var pending = db.NewYearGifts.Single(g => g.SwineId == 53);
        var sent = sender.Deliveries.Count;
        await Open(53, message);
        Check(pending.PendingAnnouncement != null && pending.OpenedAt != null && sender.Deliveries.Count == sent,
            "после ошибки отправки повторное нажатие не переигрывает подарок");
        await campaign.SendAsync(chat);
        await campaign.SendAsync(chat);
        Check(sender.Deliveries.Count == sent + 1 && sender.Deliveries.Last().Message.Text == pending.PendingAnnouncement,
            "повторный запуск досылает только сохранённое объявление");

        await Open(52, message);
        var gift = db.NewYearGifts.AsTracking().Single(g => g.SwineId == 52);
        gift.Kind = GiftKind.DuelChance;
        gift.Amount = 20;
        gift.Remaining = 1;
        await db.SaveChangesAsync(token);
        var fighter = db.Swines.Single(s => s.SwineId == 52);
        await stats.GetAsync(fighter, now, 18);
        await Decline(52, 18);
        Check(gift.Remaining == 1, "просмотр и отказ не расходуют боевой бонус");
        var duel = new DuelRequest { AttackerId = 52, DefenderId = 18, DateTime = now };
        db.DuelRequests.Add(duel);
        await db.SaveChangesAsync(token);
        await sp.GetRequiredService<CallbackQueryHandler>().Handle(new TG.CallbackQuery
        {
            Id = "accept", Data = $"accept_{duel.RequestId}", From = new TG.User { Id = 18 }
        }, token);
        Check(gift.Remaining == 0 && (await stats.GetAsync(fighter, now, 18)).GiftPercent == 0,
            "последний заряд списан в принятом бою");

        gift.Kind = GiftKind.FreeDecline;
        gift.Remaining = 1;
        await db.SaveChangesAsync(token);
        Check((await Decline(41, 52)).Contains("без штрафа") && !(await Decline(41, 52)).Contains("без штрафа"),
            "разовые отказы заканчиваются");

        async Task Feed(Result result, int amount)
        {
            var old = db.Swines.Single(s => s.SwineId == 52).Weight;
            var feed = new FeedResult { OldWeight = old, Result = result, Amount = amount, UtcDT = now, Luck = 0.5 };
            var command = ActivatorUtilities.CreateInstance<FeedCommand>(sp, new FixedFeed(feed));
            await command.Execute(new Update("/feed", 1, 52, 52, chat, false));
        }

        gift.Kind = GiftKind.IgnoreThrowup;
        gift.Remaining = 1;
        await db.SaveChangesAsync(token);
        var before = db.Swines.Single(s => s.SwineId == 52).Weight;
        await Feed(Result.Throwup, 0);
        Check(gift.Remaining == 1, "уже сдержанный блёв не расходует подарок");
        await Feed(Result.Throwup, -20);
        await Feed(Result.Throwup, -20);
        Check(gift.Remaining == 0 && db.Swines.Single(s => s.SwineId == 52).Weight == before - 20,
            "защита сработала один раз");
        gift.Kind = GiftKind.ExtraFeed;
        gift.Amount = 10;
        gift.Remaining = 1;
        await db.SaveChangesAsync(token);
        await Feed(Result.FirstFeed, 5);
        Check(gift.Remaining == 0 && db.Feeds.Single().Amount == 15, "пирог попал в порцию");

        var slaughter = ActivatorUtilities.CreateInstance<SlaughterCommand>(sp);
        await slaughter.Execute(new Update("/slaughter", 1, 18, 18, chat, false), "yes");
        await db.SaveChangesAsync(token);
        var heir = db.Swines.Single(s => s.OwnerId == 18);
        var count = sender.Deliveries.Count;
        await Open(18, message);
        Check(sender.Deliveries.Count == count && heir.SwineId != 18 &&
              !db.NewYearGifts.Any(g => g.SwineId == 18 || g.SwineId == heir.SwineId) &&
              !db.Achievements.Any(a => a.Type == AchievementType.NewYearRematch || a.Type == AchievementType.NewYearTruce) &&
              !await SpecialGifts.HasTruceAsync(db, 41, heir.SwineId), "наследник не получает подарок и эффекты");
    }

    private static void CheckGiftText()
    {
        static string Describe(GiftKind kind, int count) =>
            new NewYearGift { Kind = kind, Remaining = count, Amount = 15 }.Describe();

        Check(Describe(GiftKind.DuelChance, 1).EndsWith("на следующий бой.") &&
              Describe(GiftKind.DuelChance, 3).EndsWith("+15% к шансу победы на следующие 3 боя.") &&
              Describe(GiftKind.DuelChance, 5).EndsWith("на следующие 5 боёв."), "склонение количества боёв");
        Check(Describe(GiftKind.IgnoreThrowup, 1).EndsWith("1 сдерживание блёва") &&
              Describe(GiftKind.IgnoreThrowup, 2).EndsWith("2 сдерживания блёвов") &&
              Describe(GiftKind.IgnoreThrowup, 5).EndsWith("5 сдерживаний блёвов"), "склонение количества сдерживаний");
        Check(Describe(GiftKind.ExtraFeed, 1).EndsWith("на следующую кормёжку") &&
              Describe(GiftKind.ExtraFeed, 4).EndsWith("на следующие 4 кормёжки") &&
              Describe(GiftKind.ExtraFeed, 10).EndsWith("+15 кг на следующих 10 кормёжек"), "склонение количества кормёжек");
        Check(Describe(GiftKind.FreeDecline, 1).EndsWith("от 1 дуэли без штрафа") &&
              Describe(GiftKind.FreeDecline, 2).EndsWith("Можно отказаться от 2 дуэлей без штрафа") &&
              Describe(GiftKind.FreeDecline, 5).EndsWith("от 5 дуэлей без штрафа"), "родительный падеж после «от»");
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException(description);
        Console.WriteLine($"OK   Подарки: {description}");
    }

    private class FixedFeed(FeedResult feed) : IFeedGeneratorFactory, IFeedGenerator
    {
        public Task<IFeedGenerator> Create(int? swineId) => Task.FromResult<IFeedGenerator>(this);
        public Task<FeedResult> Generate() => Task.FromResult(feed);
    }
}
