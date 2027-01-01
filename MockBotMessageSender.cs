using SwineBot.BotMessages;
using SwineBot.Senders;
using Telegram.Bot.Types;
using Update = SwineBot.Updates.Update;

namespace SwineTests;

/// <summary>Куда ушло сообщение: адресата знает только отправитель — фолбэк меняет его по ходу дела.</summary>
public record Delivery(long ChatId, bool IsPrivateChat, IBotMessage Message);

/// <summary>
/// Collects everything the bot would have sent to Telegram. Message ids are fake but
/// non-null: commands like /duel store the id of the sent message in the database.
/// </summary>
public class MockBotMessageSender : IBotMessageSender
{
    private readonly List<IBotMessage> _messages = [];
    private int _nextMessageId = 1000;

    public IReadOnlyList<IBotMessage> MessagesHistory => _messages;

    /// <summary>
    /// Чаты, куда бот не может написать первым. Так Telegram отвечает 403 тому, кто ни разу
    /// не открывал чат с ботом; вызов на дуэль из лички в этом случае должен уйти в беседу.
    /// </summary>
    public HashSet<long> UndeliverableChats { get; } = [];

    public List<Delivery> Deliveries { get; } = [];

    public async Task<Message> Send(Update update, IBotMessage botMessage)
    {
        var recepient = update.Recepient;
        var fallback = (SwineBot.Updates.Recepient)null;

        if (botMessage is ICustomRecepientMessage { CustomRecepient: { } customRecepient } customRecepientMessage)
        {
            recepient = customRecepient;
            fallback = customRecepientMessage.FallbackRecepient;
        }

        return await MessageDelivery.Send(r =>
        {
            if (UndeliverableChats.Contains(r.ChatId))
                throw new InvalidOperationException($"Bot can't initiate conversation with a user [{r.ChatId}]");

            _messages.Add(botMessage);
            Deliveries.Add(new Delivery(r.ChatId, r.IsPrivateChat, botMessage));

            return Task.FromResult(new Message { Id = _nextMessageId++, Chat = new Chat { Id = r.ChatId } });
        }, recepient, fallback);
    }
}
