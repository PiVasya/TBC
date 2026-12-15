#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Bot.Types;
using GeneratedBot.Storage;
using System.Text.Json;
using GeneratedBot.Web;

namespace GeneratedBot
{
    class Program
    {
        
        private static readonly Dictionary<long, WaitForResponseResult> _pendingQuestion = new();

        // === 1. Создаём все ноды кроме ActionNode ===
        {{ for node in Nodes }}
            {{ if node.Type == "TextNode" }}
        static readonly TextNode {{ node.VarName }}
            = new TextNode({{ node.ConstructorArgs }})
        {
            Id = {{ node.IdLiteral }},
            {{ if node.HasLogUsage    }}LogUsage    = {{ node.LogUsage }},{{ end }}
            {{ if node.HasNotifyAdmin }}NotifyAdmin = {{ node.NotifyAdmin }},{{ end }}
            {{ if node.HasSaveToDb    }}SaveToDb    = {{ node.SaveToDb }},{{ end }}
            {{ if node.HasDelete      }}DeleteAfter = {{ node.DeleteAfter }},{{ end }}
            {{ if node.HasDuration    }}DurationSeconds = {{ node.DurationSeconds }},{{ end }}
        };
            {{ end }}

            {{ if node.Type == "DelayNode" }}
        static readonly DelayNode {{ node.VarName }}
            = new DelayNode({{ node.ConstructorArgs }})
        {
            Id = {{ node.IdLiteral }},
            {{ if node.HasLogUsage    }}LogUsage    = {{ node.LogUsage }},{{ end }}
            {{ if node.HasNotifyAdmin }}NotifyAdmin = {{ node.NotifyAdmin }},{{ end }}
            {{ if node.HasSaveToDb    }}SaveToDb    = {{ node.SaveToDb }},{{ end }}
        };
            {{ end }}

            {{ if node.Type == "QuestionNode" }}
        static readonly QuestionNode {{ node.VarName }}
            = new QuestionNode({{ node.ConstructorArgs }})
        {
            Id = {{ node.IdLiteral }},
            {{ if node.HasLogUsage    }}LogUsage    = {{ node.LogUsage }},{{ end }}
            {{ if node.HasNotifyAdmin }}NotifyAdmin = {{ node.NotifyAdmin }},{{ end }}
            {{ if node.HasSaveToDb    }}SaveToDb    = {{ node.SaveToDb }},{{ end }}
            {{ if node.HasDelete      }}DeleteAfter = {{ node.DeleteAfter }},{{ end }}
        };
            {{ end }}
        {{ end }}

        // === 2. Создаём ActionNode (пока без кнопок) ===
        {{ for node in Nodes }}
            {{ if node.Type == "ActionNode" }}
        static readonly ActionNode {{ node.VarName }}
            = new ActionNode({{ node.ConstructorArgs }})
        {
            Id = {{ node.IdLiteral }},
            {{ if node.HasLogUsage    }}LogUsage    = {{ node.LogUsage }},{{ end }}
            {{ if node.HasNotifyAdmin }}NotifyAdmin = {{ node.NotifyAdmin }},{{ end }}
            {{ if node.HasSaveToDb    }}SaveToDb    = {{ node.SaveToDb }},{{ end }}
            {{ if node.HasDelete      }}DeleteAfter = {{ node.DeleteAfter }},{{ end }}
            {{ if node.HasColumnLayout      }}ColumnLayout = {{ node.ColumnLayout }},{{ end }}
        };
            {{ end }}
        {{ end }}

        // === 3. Статический конструктор: Next + кнопки ===
        static Program()
        {
            BotConfig.AdminChatId = {{ AdminChatId }};
#if TBC_PORTABLE || TBC_ANDROID
            if (BotConfig.AdminChatId == 0) BotConfig.AdminChatId = null;
#endif
            BotConfig.BotId = {{ BotId }};
            BotConfig.SchemaId = {{ SchemaId }};
            // 3.1 Линейные переходы
            {{ for link in Links }}
            {{ link.ParentVar }}.Next = {{ link.ChildVar }};
            {{ end }}

            // 3.2 Кнопочные ActionNode → Buttons.Add
            {{ for node in Nodes }}
                {{ if node.Type == "ActionNode" }}
                    {{ for btn in node.Buttons }}
            {{ node.VarName }}.Buttons.Add((
                {{ btn.LabelLiteral }},
                {{ btn.NextVar }}
            ));
                    {{ end }}
                {{ end }}
            {{ end }}
        }

#if TBC_ANDROID
        internal static async Task RunAndroidAsync(string database, string token, CancellationToken stoppingToken, Action changed)
        {
            _pendingQuestion.Clear();
            ActionNode.ClearPending();
            using var journal = new BotJournal(database, BotConfig.BotId, BotConfig.SchemaId, token);
            BotConfig.Journal = journal;
            journal.Changed += changed;
            changed();
            try { await PollTelegramAsync(token, stoppingToken); }
            finally { journal.Changed -= changed; }
        }
#elif TBC_PORTABLE
        static async Task Main(string[] args)
        {
            try { await PortableRuntime.RunAsync(args, PollTelegramAsync); }
            catch (Exception ex)
            {
                // Do not write exception messages or request URLs that can contain credentials.
                Console.Error.WriteLine($"Portable bot initialization failed ({ex.GetType().Name}). Check the data directory, token and network; use --configure to set a token.");
                Environment.ExitCode = 1;
            }
        }
#else
        static async Task Main()
        {
            try
            {
                const string token = {{ TelegramTokenLiteral }};
                const string database = "/data/bot.db";
                var instance = Environment.GetEnvironmentVariable("TBC_WEB_INSTANCE")
                    ?? throw new InvalidOperationException("Missing bot web route identity.");
                using var journal = new BotJournal(database, BotConfig.BotId, BotConfig.SchemaId, token);
                BotConfig.Journal = journal;
                await using var app = BotDashboard.Create(database, BotConfig.BotId, BotConfig.SchemaId,
                    instance, stoppingToken => PollTelegramAsync(token, stoppingToken), journal: journal);
                // Generic host handles SIGTERM/Ctrl+C and awaits the polling worker before journal disposal.
                await app.RunAsync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Bot storage/runtime initialization or shutdown failed ({ex.GetType().Name}).");
                Environment.ExitCode = 1;
            }
        }

#endif

        private static async Task PollTelegramAsync(string token, CancellationToken stoppingToken)
        {
            using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            try
            {
                var bot = new TelegramBotClient(token);
                await RuntimeLog.ApiAsync("DeleteWebhook", async () =>
                {
                    await bot.DeleteWebhook(cancellationToken: shutdown.Token);
                    return true;
                });
                RuntimeLog.Write("PollingStarted", "Succeeded");
                Console.WriteLine("Bot started...");
                await bot.ReceiveAsync(UpdateHandler, ErrorHandler, cancellationToken: shutdown.Token);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (Exception ex)
            {
                RuntimeLog.Write("RuntimeError", "Failed", error: ex);
                Console.Error.WriteLine($"Bot runtime failed ({ex.GetType().Name}).");
#if TBC_ANDROID
                throw;
#else
                Environment.ExitCode = 1;
#endif
            }
            finally
            {
                shutdown.Cancel();
                await RuntimeLog.DrainDeletesAsync();
            }
        }

        static async Task UpdateHandler(ITelegramBotClient bot, Update upd, CancellationToken ct)
        {
            try
            {
                RuntimeLog.SetUpdate(upd);
                // Persist all received updates, including those unsupported by the graph.
                RuntimeLog.ObserveUpdate(upd);
                if (upd.Message?.Text is string answer && _pendingQuestion.TryGetValue(upd.Message.Chat.Id, out var wr))
                {
                    _pendingQuestion.Remove(upd.Message.Chat.Id);
                    RuntimeLog.Write("QuestionAnswer", chatId: upd.Message.Chat.Id, node: wr.Node,
                        content: answer, messageId: upd.Message.Id);
                    var next = wr.OnResponse(answer, upd.Message.Id);
                    RuntimeLog.Transition(wr.Node, next, upd.Message.Chat.Id);
                    await Run(next, bot, upd.Message.Chat.Id, ct);
                }
                else if (upd.CallbackQuery is { } callback)
                {
                    if (callback.Message is { } message && callback.Data is string data &&
                        ActionNode.TryTakeNext(message.Chat.Id, data, out var nextA))
                        await Run(nextA, bot, message.Chat.Id, ct);
                    else
                        RuntimeLog.Write("CallbackIgnored", content: callback.Data,
                            chatId: callback.Message?.Chat.Id, messageId: callback.Message?.Id);
                }
                else if (upd.Message?.Text is string cmd)
                {
                    var chatId = upd.Message.Chat.Id;
                    INode? start = cmd switch {
                        {{ for c in Commands }}
                        {{ c.CommandLiteral }} => {{ c.NodeVar }},
                        {{ end }}
                        _ => {{ DefaultNodeVar }}
                    };
                    RuntimeLog.Write("ScenarioEntry", chatId: chatId, node: start, content: cmd,
                        messageId: upd.Message.Id);
                    await Run(start, bot, chatId, ct);
                }
                else RuntimeLog.Write("UpdateIgnored");
                RuntimeLog.Write("UpdateHandled", "Succeeded");
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                RuntimeLog.Write("UpdateHandled", "Cancelled", error: ex);
                throw;
            }
            catch (Exception ex)
            {
                RuntimeLog.Write("UpdateHandled", "Failed", error: ex);
                throw;
            }
            finally { RuntimeLog.ClearUpdate(); }
        }

        static Task ErrorHandler(ITelegramBotClient bot, Exception ex, CancellationToken ct)
        {
            RuntimeLog.Write("TelegramPollingError", ct.IsCancellationRequested ? "Cancelled" : "Failed", error: ex);
            Console.Error.WriteLine($"Telegram polling error ({ex.GetType().Name}).");
            return Task.CompletedTask;
        }

        static async Task Run(INode? start, ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            var current = start;
            while (current != null)
            {
                ct.ThrowIfCancellationRequested();
                var node = current;
                var execution = Guid.NewGuid().ToString("N");
                RuntimeLog.Write("NodeExecution", "Started", chatId, node, operationId: execution);
                try
                {
                    var result = await node.ExecuteAsync(bot, chatId, ct);
                    switch (result)
                    {
                        case NextResult nr:
                            current = nr.Next; break;
                        case DelayResult dr:
                            if (dr.Delay > TimeSpan.Zero) await Task.Delay(dr.Delay, ct);
                            current = dr.Next; break;
                        case BranchResult:
                            current = null; break;
                        case WaitForResponseResult wr:
                            _pendingQuestion[chatId] = wr;
                            current = null; break;
                        default: throw new InvalidOperationException("Unknown node result.");
                    }
                    RuntimeLog.Write("NodeExecution", "Succeeded", chatId, node,
                        operationId: execution, payload: result.GetType().Name);
                    if (result is NextResult or DelayResult) RuntimeLog.Transition(node, current, chatId);
                    else RuntimeLog.Write("WaitingForInput", chatId: chatId, node: node, payload: result.GetType().Name);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    RuntimeLog.Write("NodeExecution", "Cancelled", chatId, node, operationId: execution, error: ex);
                    throw;
                }
                catch (Exception ex)
                {
                    RuntimeLog.Write("NodeExecution", "Failed", chatId, node, operationId: execution, error: ex);
                    throw;
                }
            }
        }
    }
}

namespace GeneratedBot
{
    internal interface INode
    {
        string Id { get; }
        Task<NodeResult> ExecuteAsync(
            ITelegramBotClient bot,
            long chatId,
            CancellationToken ct);
    }

    internal class TextNode : INode
    {
        public string Id { get; init; } = "";
        public string Text { get; }
        public INode? Next { get; set; }

        public bool LogUsage { get; set; }
        public bool NotifyAdmin { get; set; }
        public bool SaveToDb { get; set; }
        public bool DeleteAfter { get; set; }
        public int DurationSeconds { get; set; }

        public TextNode(string text) => Text = text;

        public async Task<NodeResult> ExecuteAsync(
            ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            var chat = await RuntimeLog.ApiAsync("GetChat", () => bot.GetChat(chatId, cancellationToken: ct), chatId, this);

            if (LogUsage)
                Console.WriteLine($"[TextNode] Chat {chatId}: sending message at node {Id}");

            if (NotifyAdmin && BotConfig.AdminChatId.HasValue)
            {
                await RuntimeLog.SendAsync(bot, BotConfig.AdminChatId.Value,
                    $"[Notify] Человек @{chat.Username} {chatId} достиг “{Text}”", this, ct,
                    kind: "AdminNotification");
            }
                

            var msg = await RuntimeLog.SendAsync(bot, chatId, Text, this, ct, saveRequested: SaveToDb);
            if (DeleteAfter && DurationSeconds > 0)
                RuntimeLog.ScheduleDelete(bot, chatId, msg.Id, this, DurationSeconds, ct);

            return new NextResult(Next);
        }
    }

    internal class DelayNode : INode
    {
        public string Id { get; init; } = "";
        public int Seconds { get; }
        public INode? Next { get; set; }
        public bool LogUsage { get; set; }
        public bool NotifyAdmin { get; set; }
        public bool SaveToDb { get; set; }
        public int DurationSeconds { get; set; }


        public DelayNode(int seconds) => Seconds = seconds;

        public Task<NodeResult> ExecuteAsync(
            ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            if (LogUsage)
                Console.WriteLine($"[DelayNode] Chat {chatId}: delaying {Seconds}s");

            RuntimeLog.Write("DelayScheduled", chatId: chatId, node: this, payload: Seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Task.FromResult<NodeResult>(
                new DelayResult(TimeSpan.FromSeconds(Seconds), Next)
            );
        }
    }

    internal class ActionNode : INode
    {
        public string Id { get; init; } = "";

        public int DurationSeconds { get; set; }
        public bool LogUsage { get; set; }
        public bool NotifyAdmin { get; set; }
        public bool SaveToDb { get; set; }
        public bool DeleteAfter { get; set; }
        public bool ColumnLayout { get; set; }
        public string Text { get; }
        public List<(string Label, INode? Next)> Buttons { get; }
        // храним для каждого чата: карта кнопок, Id отправленного сообщения,
        // флаг DeleteAfter, сам бот и token отмены
        private static readonly Dictionary<
            long,
            (Dictionary<string, INode?> Map, int MessageId, bool Delete, ITelegramBotClient Bot, CancellationToken Ct, ActionNode Node)
        > _pending = new();

#if TBC_ANDROID
        internal static void ClearPending() => _pending.Clear();
#endif

        public ActionNode(string text, List<(string, INode?)> buttons)
        {
            Text = text;
            Buttons = buttons;
        }

    public async Task<NodeResult> ExecuteAsync(
        ITelegramBotClient bot,
        long chatId,
        CancellationToken ct)
    {
        // 1. Заголовок-вопрос
        if (LogUsage)
            Console.WriteLine($"[ActionNode] Chat {chatId}: sending buttons at node {Id}");

        if (NotifyAdmin && BotConfig.AdminChatId.HasValue)
            await RuntimeLog.SendAsync(bot, BotConfig.AdminChatId.Value,
                $"[Notify] Chat {chatId} reached ActionNode “{Text}”", this, ct, kind: "AdminNotification");

        // 2. Собираем строки клавиатуры
        List<List<InlineKeyboardButton>> rows;

        if (ColumnLayout)                       // ▸ ОДНА кнопка = одна строка
        {
            rows = Buttons
                .Select(b => new List<InlineKeyboardButton> {
                    InlineKeyboardButton.WithCallbackData(b.Label, b.Label)
                })
                .ToList();
        }
        else                                    // ▸ «старый» алгоритм автопереноса
        {
            int limit = (int)(Text.Length * 0.9);
            rows = new();
            var current = new List<InlineKeyboardButton>();
            int currentMax = 0;

            void Flush()
            {
                if (current.Count == 0) return;
                rows.Add(current);
                current     = new();
                currentMax  = 0;
            }

            foreach (var (label, _) in Buttons)
            {
                int newMax   = Math.Max(currentMax, label.Length);
                int newWidth = newMax * (current.Count + 1);

                if (current.Count > 0 && newWidth > limit)
                    Flush();

                current.Add(InlineKeyboardButton.WithCallbackData(label, label));
                currentMax = newMax;
            }
            Flush();
        }

        var markup = new InlineKeyboardMarkup(rows.Select(r => r.ToArray()));

        // 3. Карта переходов
        var map = Buttons.ToDictionary(b => b.Label, b => b.Next);

        // 4. Отправляем
        var msg = await RuntimeLog.SendAsync(bot, chatId, Text, this, ct,
            markup, SaveToDb);
        _pending[chatId] = (map, msg.Id, DeleteAfter, bot, ct, this);
        return new BranchResult(markup, map);
    }


        public static bool TryTakeNext(
            long chatId,
            string data,
            out INode? next)
        {
            next = null;
            if (_pending.TryGetValue(chatId, out var entry) &&
                entry.Map.TryGetValue(data, out next))
            {
                // убираем из ожидания, чтобы не реагировать дважды
                _pending.Remove(chatId);

                RuntimeLog.Write("ButtonPressed", chatId: chatId, node: entry.Node,
                    content: data, messageId: entry.MessageId);
                RuntimeLog.Transition(entry.Node, next, chatId);
                if (entry.Delete && entry.MessageId != 0)
                    RuntimeLog.ScheduleDelete(entry.Bot, chatId, entry.MessageId, entry.Node, 1, entry.Ct);

                return true;
            }
            return false;
        }
    }


    internal class QuestionNode : INode
    {
        public string Id { get; init; } = "";
        public string Text { get; }
        public INode? Next { get; set; }

        public bool LogUsage { get; set; }
        public bool NotifyAdmin { get; set; }
        public bool SaveToDb { get; set; }
        public bool DeleteAfter { get; set; }
        public int DurationSeconds { get; set; }

        public QuestionNode(string text) => Text = text;

        public async Task<NodeResult> ExecuteAsync(
            ITelegramBotClient bot,
            long chatId,
            CancellationToken ct)
        {
            if (LogUsage)
                Console.WriteLine($"[QuestionNode] Chat {chatId}: asking at node {Id}");

            if (NotifyAdmin && BotConfig.AdminChatId.HasValue)
            {
                await RuntimeLog.SendAsync(bot, BotConfig.AdminChatId.Value,
                    $"[Notify] Chat {chatId} reached QuestionNode “{Text}”", this, ct, kind: "AdminNotification");
            }

            var questionMsg = await RuntimeLog.SendAsync(bot, chatId, Text, this, ct, saveRequested: SaveToDb);
            if (DeleteAfter && DurationSeconds > 0)
                RuntimeLog.ScheduleDelete(bot, chatId, questionMsg.Id, this, DurationSeconds, ct);

            return new WaitForResponseResult(
                node: this,
                prompt: Text,
                onResponse: (answer, answerMessageId) =>
                {
                    if (LogUsage)
                        Console.WriteLine($"[QuestionNode] Chat {chatId}: answered at node {Id}");
                    if (DeleteAfter)
                    {
                        RuntimeLog.ScheduleDelete(bot, chatId, questionMsg.Id, this, 1, ct);
                        // The actual incoming message ID is available, no guessing +1.
                        RuntimeLog.ScheduleDelete(bot, chatId, answerMessageId, this, 1, ct);
                    }
                    return Next;
                }
            );
        }
    }
}





namespace GeneratedBot
{
    internal abstract class NodeResult { }

    internal sealed class NextResult : NodeResult
    {
        internal INode? Next { get; }
        internal NextResult(INode? next) => Next = next;
    }

    internal sealed class DelayResult : NodeResult
    {
        internal TimeSpan Delay { get; }
        internal INode? Next { get; }
        internal DelayResult(TimeSpan delay, INode? next)
        {
            Delay = delay;
            Next = next;
        }
    }

    internal sealed class BranchResult : NodeResult
    {
        internal InlineKeyboardMarkup Markup { get; }
        internal Dictionary<string, INode?> Map { get; }
        internal BranchResult(
            InlineKeyboardMarkup markup,
            Dictionary<string, INode?> map)
        {
            Markup = markup;
            Map = map;
        }
    }

    // Вернули вариант с делегатом, чтобы вся логика была внутри QuestionNode
    internal sealed class WaitForResponseResult : NodeResult
    {
        internal string Prompt { get; }
        internal INode Node { get; }
        internal Func<string, int, INode?> OnResponse { get; }
        internal WaitForResponseResult(
            INode node, string prompt,
            Func<string, int, INode?> onResponse)
        {
            Node = node;
            Prompt = prompt;
            OnResponse = onResponse;
        }
    }
}


namespace GeneratedBot
{
    internal static class BotConfig
    {
        /// <summary>
        /// Chat-ID админа. Если null — уведомления в админку не шлём.
        /// </summary>
        public static long? AdminChatId { get; set; }
        public static int BotId { get; set; }

        public static int SchemaId { get; set; }
        public static BotJournal Journal { get; set; } = null!;
    }
}

namespace GeneratedBot
{
    // Centralized instrumentation for all runtime operations without changing the
    // graph executor or introducing another web server/framework.
    internal static class RuntimeLog
    {
        private sealed record UpdateContext(int UpdateId, long? ChatId, long? UserId);
        private static readonly AsyncLocal<UpdateContext?> Current = new();
        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };
        private static readonly List<Task> Deletes = new();
        private static readonly object DeleteLock = new();

        public static void SetUpdate(Update upd)
        {
            var message = upd.Message ?? upd.EditedMessage ?? upd.ChannelPost ?? upd.EditedChannelPost
                ?? upd.BusinessMessage ?? upd.EditedBusinessMessage;
            var user = upd.CallbackQuery?.From ?? message?.From ?? upd.InlineQuery?.From
                ?? upd.ChosenInlineResult?.From ?? upd.ChatJoinRequest?.From
                ?? upd.MyChatMember?.From ?? upd.ChatMember?.From;
            Current.Value = new UpdateContext(upd.Id,
                message?.Chat.Id ?? upd.CallbackQuery?.Message?.Chat.Id ?? upd.ChatJoinRequest?.Chat.Id,
                user?.Id);
        }

        public static void ClearUpdate() => Current.Value = null;

        public static void ObserveUpdate(Update upd)
        {
            var message = upd.Message ?? upd.EditedMessage ?? upd.ChannelPost ?? upd.EditedChannelPost
                ?? upd.BusinessMessage ?? upd.EditedBusinessMessage;
            var user = upd.CallbackQuery?.From ?? message?.From ?? upd.InlineQuery?.From
                ?? upd.ChosenInlineResult?.From ?? upd.ChatJoinRequest?.From
                ?? upd.MyChatMember?.From ?? upd.ChatMember?.From;
            var chat = message?.Chat ?? upd.CallbackQuery?.Message?.Chat ?? upd.ChatJoinRequest?.Chat
                ?? upd.MyChatMember?.Chat ?? upd.ChatMember?.Chat;
            var now = DateTime.UtcNow;
            var journal = BotConfig.Journal;
            journal.Write(journal.NewEvent(message is null ? "IncomingUpdate" : "IncomingMessage",
                chatId: chat?.Id, userId: user?.Id, updateId: upd.Id,
                messageId: message?.Id ?? upd.CallbackQuery?.Message?.Id,
                content: message?.Text ?? message?.Caption ?? upd.CallbackQuery?.Data,
                payload: JsonSerializer.Serialize(upd, JsonOptions)),
                user is null ? null : new BotUser { Id = user.Id, Username = user.Username,
                    FirstName = user.FirstName, LastName = user.LastName, FirstSeenUtc = now, LastSeenUtc = now },
                chat is null ? null : new BotChat { Id = chat.Id, Type = chat.Type.ToString(),
                    FirstSeenUtc = now, LastSeenUtc = now });
        }

        public static void Write(string kind, string outcome = "Observed", long? chatId = null,
            INode? node = null, int? messageId = null, string? content = null, string? payload = null,
            string? operationId = null, bool? saveRequested = null, Exception? error = null)
        {
            var journal = BotConfig.Journal;
            var update = Current.Value;
            journal.Write(journal.NewEvent(kind, outcome, operationId,
                chatId ?? update?.ChatId, update?.UserId, messageId, update?.UpdateId,
                node?.Id, node?.GetType().Name, content, payload, saveRequested, error));
        }

        public static void Transition(INode from, INode? to, long chatId) =>
            Write("NodeTransition", chatId: chatId, node: from, payload: to?.Id);

        // Write the attempt before calling Telegram. Do not retry an uncertain
        // response (e.g. Telegram sent the message but the connection failed).
        public static async Task<T> ApiAsync<T>(string kind, Func<Task<T>> action,
            long? chatId = null, INode? node = null, int? messageId = null,
            string? content = null, string? payload = null, bool? saveRequested = null)
        {
            var operation = Guid.NewGuid().ToString("N");
            Write(kind, "Started", chatId, node, messageId, content, payload, operation, saveRequested);
            T result;
            try { result = await action(); }
            catch (Exception ex)
            {
                Write(kind, ex is OperationCanceledException ? "Cancelled" : "Failed", chatId, node,
                    messageId, content, payload, operation, saveRequested, ex);
                throw;
            }
            // Keep the actual message ID and returned content, not a guessed ID.
            if (result is Message sent)
                Write(kind, "Succeeded", chatId, node, sent.Id, content,
                    JsonSerializer.Serialize(sent, JsonOptions), operation, saveRequested);
            else Write(kind, "Succeeded", chatId, node, messageId, content, payload, operation, saveRequested);
            return result;
        }

        public static Task<Message> SendAsync(ITelegramBotClient bot, long chatId, string text,
            INode node, CancellationToken ct, InlineKeyboardMarkup? markup = null,
            bool? saveRequested = null, string kind = "MessageSend") =>
            ApiAsync(kind, () => bot.SendMessage(chatId, text, replyMarkup: markup, cancellationToken: ct),
                chatId, node, content: text, payload: markup is null ? null : JsonSerializer.Serialize(markup, JsonOptions),
                saveRequested: saveRequested);

        public static void ScheduleDelete(ITelegramBotClient bot, long chatId, int messageId,
            INode node, int seconds, CancellationToken ct)
        {
            Write("MessageDeleteScheduled", chatId: chatId, node: node, messageId: messageId,
                payload: seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            lock (DeleteLock)
            {
                Deletes.RemoveAll(task => task.IsCompleted);
                Deletes.Add(DeleteLaterAsync());
            }

            async Task DeleteLaterAsync()
            {
                try { await Task.Delay(TimeSpan.FromSeconds(seconds), ct); }
                catch (OperationCanceledException ex)
                {
                    try { Write("MessageDelete", "Cancelled", chatId, node, messageId, error: ex); }
                    catch (Exception dbError) { Console.Error.WriteLine($"Deletion journal failed ({dbError.GetType().Name})."); }
                    return;
                }
                try
                {
                    await ApiAsync("MessageDelete", async () =>
                    {
                        await bot.DeleteMessage(chatId, messageId, ct);
                        return true;
                    }, chatId, node, messageId);
                }
                catch (Exception ex) { Console.Error.WriteLine($"Scheduled deletion failed ({ex.GetType().Name})."); }
            }
        }

        public static Task DrainDeletesAsync()
        {
            lock (DeleteLock) return Task.WhenAll(Deletes.ToArray());
        }
    }
}
