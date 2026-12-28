using System.Collections.Generic;

namespace Sanakan.Api.Models
{
    /// <summary>
    /// Wynik wyzwolenia wielu kart
    /// </summary>
    public class CardsUnleashResult
    {
        /// <summary>
        /// WID wyzwolonych kart
        /// </summary>
        public List<ulong> Ids { get; set; }
        /// <summary>
        /// Łączny pobrany koszt w CT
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
