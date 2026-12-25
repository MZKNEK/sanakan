namespace Sanakan.Api.Models
{
    /// <summary>
    /// Wynik wyzwolenia karty
    /// </summary>
    public class CardUnleashResult
    {
        /// <summary>
        /// WID wyzwolonej karty
        /// </summary>
        public ulong Id { get; set; }
        /// <summary>
        /// Pobrany koszt w CT
        /// </summary>
        public long Cost { get; set; }
        /// <summary>
        /// Saldo CT po wyzwoleniu
        /// </summary>
        public long Ct { get; set; }
        /// <summary>
        /// Karma po wyzwoleniu
        /// </summary>
        public double Karma { get; set; }
    }
}
