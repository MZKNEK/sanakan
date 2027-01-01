#pragma warning disable 1591

using System;
using Sanakan.Database.Models;
using Sanakan.Extensions;

namespace Sanakan.Api.Models
{
    /// <summary>
    /// Gracz z postacią lub tytułem na publicznej liście życzeń (jak w komendach kc i kca)
    /// </summary>
    public class WishlistWisher
    {
        /// <summary>
        /// Id użytkownika discorda
        /// </summary>
        public ulong DiscordId { get; set; }
        /// <summary>
        /// Id użytkownika shindena, 0 gdy gracz nie ma połączonego konta
        /// </summary>
        public ulong ShindenId { get; set; }
        /// <summary>
        /// Nazwa do wyświetlenia: nick z shindena, a bez konta na shindenie (lub gdy shinden jest niedostępny) pseudonim z głównego serwera; null, gdy bot nie zna gracza
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Czy gracz jest aktywny (nieaktywni są w bocie w osobnej sekcji)
        /// </summary>
        public bool IsActive { get; set; }

        public static WishlistWisher From(GameDeck deck, DateTime now, string name) => new WishlistWisher
        {
            DiscordId = deck.Id,
            ShindenId = deck.User?.Shinden ?? 0,
            Name = name,
            IsActive = deck.IsUserActive(now),
        };
    }
}
