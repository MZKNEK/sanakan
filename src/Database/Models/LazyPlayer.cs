using System;

namespace Sanakan.Database.Models
{
    // a player who returned the expeditions in bulk ("jestem grubym leniem")
    public class LazyPlayer
    {
        public ulong UserId { get; set; }
        public long Uses { get; set; }
        public long CardsReturned { get; set; }
        public DateTime FirstUse { get; set; }
        public DateTime LastUse { get; set; }
    }
}
