using Sanakan.Database.Models;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Api.Models
{
    /// <summary>
    /// Wygląd profilu na stronie waifu i koszt jego zmian
    /// </summary>
    public class UserSiteLook
    {
        /// <summary>
        /// Kolor przewodni w formacie hex (null - nieustawiony)
        /// </summary>
        public string Color { get; set; }
        /// <summary>
        /// Adres obrazka tła (null - nieustawiony)
        /// </summary>
        public string BackgroundImageUrl { get; set; }
        /// <summary>
        /// Adres obrazka szczegółu nakładanego na tło (null - nieustawiony)
        /// </summary>
        public string ForegroundImageUrl { get; set; }
        /// <summary>
        /// Położenie obrazka tła w % (0-100)
        /// </summary>
        public int BackgroundPosition { get; set; }
        /// <summary>
        /// Położenie obrazka szczegółu w % (0-100)
        /// </summary>
        public int ForegroundPosition { get; set; }
        /// <summary>
        /// Koszt następnej zmiany koloru w TC (płatne tylko pierwsze ustawienie, potem 0)
        /// </summary>
        public int ColorCost { get; set; }
        /// <summary>
        /// Koszt następnej zmiany tła w TC (płatne tylko pierwsze ustawienie, potem 0)
        /// </summary>
        public int BackgroundCost { get; set; }
        /// <summary>
        /// Koszt następnej zmiany szczegółu w TC (płatne tylko pierwsze ustawienie, potem 0)
        /// </summary>
        public int ForegroundCost { get; set; }
        /// <summary>
        /// Saldo TC
        /// </summary>
        public long Tc { get; set; }

        public static UserSiteLook From(User user) => new UserSiteLook
        {
            Color = user.GameDeck.ForegroundColor,
            BackgroundImageUrl = user.GameDeck.BackgroundImageUrl,
            ForegroundImageUrl = user.GameDeck.ForegroundImageUrl,
            BackgroundPosition = user.GameDeck.BackgroundPosition,
            ForegroundPosition = user.GameDeck.ForegroundPosition,
            ColorCost = SiteLook.Cost(user.GameDeck, SiteLook.Part.Color),
            BackgroundCost = SiteLook.Cost(user.GameDeck, SiteLook.Part.Background),
            ForegroundCost = SiteLook.Cost(user.GameDeck, SiteLook.Part.Foreground),
            Tc = user.TcCnt,
        };
    }

    /// <summary>
    /// Wynik zmiany wyglądu profilu na stronie waifu
    /// </summary>
    public class UserSiteLookChange
    {
        /// <summary>
        /// Pobrany koszt w TC (0, gdy ta część była już opłacona)
        /// </summary>
        public int Cost { get; set; }
        /// <summary>
        /// Wygląd po zmianie
        /// </summary>
        public UserSiteLook Look { get; set; }
    }
}
