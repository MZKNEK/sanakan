#pragma warning disable 1591

using System;

namespace Sanakan.Api.Models
{
    /// <summary>
    /// Przeniesienie konta gry na inne konto Discord
    /// </summary>
    public class AccountTransferView
    {
        /// <summary>
        /// Numer przeniesienia, potrzebny do cofnięcia
        /// </summary>
        public ulong Id { get; set; }
        /// <summary>
        /// Id Discord starego konta (po przeniesieniu nie ma go w bazie)
        /// </summary>
        public ulong From { get; set; }
        /// <summary>
        /// Id Discord nowego konta
        /// </summary>
        public ulong To { get; set; }
        /// <summary>
        /// Id Discord osoby, która przeniosła konto; 0, gdy strona go nie podała
        /// </summary>
        public ulong RequestedBy { get; set; }
        /// <summary>
        /// Kiedy przeniesiono
        /// </summary>
        public DateTime Date { get; set; }
        /// <summary>
        /// Kiedy cofnięto; null, gdy nie cofnięto
        /// </summary>
        public DateTime? RevertedAt { get; set; }
        /// <summary>
        /// Do kiedy można cofnąć
        /// </summary>
        public DateTime UndoUntil { get; set; }
        /// <summary>
        /// Czy można teraz cofnąć (nie cofnięte i nie minął termin)
        /// </summary>
        public bool CanUndo { get; set; }
        /// <summary>
        /// Czy są zachowane zastąpione dane nowego konta; false, gdy nie miało danych, po cofnięciu i po terminie
        /// </summary>
        public bool KeptTargetData { get; set; }

        public static AccountTransferView Of(Services.AccountMove.Summary summary, DateTime now) => new AccountTransferView
        {
            Id = summary.Id,
            From = summary.FromId,
            To = summary.ToId,
            RequestedBy = summary.DevId,
            Date = summary.Date,
            RevertedAt = summary.RevertedAt,
            UndoUntil = summary.UndoUntil,
            CanUndo = summary.CanUndo(now),
            KeptTargetData = summary.KeptTargetData,
        };

        public static AccountTransferView Of(Database.Models.AccountTransfer transfer, DateTime now) => Of(new Services.AccountMove.Summary(
            transfer.Id, transfer.FromId, transfer.ToId, transfer.DevId, transfer.Date, transfer.RevertedAt, transfer.Backup != null), now);
    }

    /// <summary>
    /// Wynik przeniesienia albo cofnięcia
    /// </summary>
    public class AccountTransferResult
    {
        /// <summary>
        /// Przeniesienie po operacji
        /// </summary>
        public AccountTransferView Transfer { get; set; }
        /// <summary>
        /// Liczba przeniesionych kart (przy cofnięciu: oddanych na stare konto)
        /// </summary>
        public int MovedCards { get; set; }
        /// <summary>
        /// Liczba usuniętych kart konta, które zostało zastąpione (przy przeniesieniu są zachowane do cofnięcia,
        /// przy cofnięciu to karty nowego konta założonego w międzyczasie pod starym id, usunięte na stałe)
        /// </summary>
        public int ReplacedCards { get; set; }
    }
}
