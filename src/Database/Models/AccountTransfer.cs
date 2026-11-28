using System;

namespace Sanakan.Database.Models
{
    // a game account moved to another Discord id by a dev, see Services.AccountMove
    public class AccountTransfer
    {
        public ulong Id { get; set; }
        public ulong FromId { get; set; }
        public ulong ToId { get; set; }
        public ulong DevId { get; set; }
        public DateTime Date { get; set; }
        public DateTime? RevertedAt { get; set; }
        // gzipped JSON of what the target account had; null when it had nothing, after the undo or when the undo period ended
        public byte[] Backup { get; set; }
    }
}
