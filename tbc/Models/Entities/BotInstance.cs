using System;
using System.Collections.Generic;

namespace tbc.Models.Entities
{
    public class BotInstance
    {
        public int Id { get; set; }
        public string Name { get; set; } = null!;
        public string? ContainerId { get; set; } = null!;
        // Last two successfully registered deployments; survive Stop and API restart.
        public string? CurrentImageId { get; set; }
        public string? PreviousImageId { get; set; }
        public string Token { get; set; } = null!;
        public string AdminId { get; set; } = null!;
        public string Status { get; set; } = null!;
        public DateTime CreatedAt { get; set; }




        // navigation
        public ICollection<BotMessage> Messages { get; set; } = new List<BotMessage>();
        public ICollection<PollSession> PollSessions { get; set; } = new List<PollSession>();
        public ICollection<BotSchema> Schemas { get; set; } = new List<BotSchema>();
    }
}
