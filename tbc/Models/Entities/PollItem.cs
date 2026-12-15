using System;

namespace tbc.Models.Entities
{
    public class PollItem
    {
        public int Id { get; set; }
        public int PollSessionId { get; set; }
        public PollSession PollSession { get; set; } = null!;

        public int BotMessageId { get; set; }
        public BotMessage BotMessage { get; set; } = null!;
        public string Prompt { get; set; } = string.Empty; // копия текста/label node
        public string Response { get; set; } = string.Empty; // текст или нажатая кнопка
        public DateTime RespondedAt { get; set; }
    }
}
