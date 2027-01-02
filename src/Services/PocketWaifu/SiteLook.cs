#pragma warning disable 1591

using Sanakan.Database.Models;
using Sanakan.Extensions;

namespace Sanakan.Services.PocketWaifu
{
    // the look of the profile on the waifu site; shared by the commands and the API
    public static class SiteLook
    {
        public const int ColorCost = 1000;
        public const int ForegroundCost = 500;
        public const int BackgroundCost = 2000;
        public const int MaxPosition = 100;

        public enum Part { Color, Foreground, Background }

        public enum Error { None, InvalidColor, NotEnoughTc }

        public sealed record Result(Error Error, int Cost);

        public static int Price(Part part) => part switch
        {
            Part.Color => ColorCost,
            Part.Foreground => ForegroundCost,
            _ => BackgroundCost,
        };

        // a part is paid for only when it is set for the first time, later changes are free
        public static int Cost(GameDeck deck, Part part) => string.IsNullOrEmpty(Get(deck, part)) ? Price(part) : 0;

        public static string Get(GameDeck deck, Part part) => part switch
        {
            Part.Color => deck.ForegroundColor,
            Part.Foreground => deck.ForegroundImageUrl,
            _ => deck.BackgroundImageUrl,
        };

        public static bool IsValidPosition(long position) => position >= 0 && position <= MaxPosition;

        // an image link has to pass ImageProcessing.CheckSiteImageUrlAsync first and be set as it returned it;
        // the user needs the GameDeck loaded; the cost is set also when TC is missing
        public static Result Set(User user, Part part, string value)
        {
            if (part == Part.Color && (value == null || !value.IsAColorInHEX()))
                return new Result(Error.InvalidColor, 0);

            var cost = Cost(user.GameDeck, part);
            if (user.TcCnt < cost)
                return new Result(Error.NotEnoughTc, cost);

            user.TcCnt -= cost;
            switch (part)
            {
                case Part.Color: user.GameDeck.ForegroundColor = value; break;
                case Part.Foreground: user.GameDeck.ForegroundImageUrl = value; break;
                default: user.GameDeck.BackgroundImageUrl = value; break;
            }

            return new Result(Error.None, cost);
        }
    }
}
