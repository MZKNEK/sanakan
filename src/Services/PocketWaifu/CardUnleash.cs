#pragma warning disable 1591

using Sanakan.Database.Models;
using Sanakan.Extensions;

namespace Sanakan.Services.PocketWaifu
{
    // wyzwól: makes an untradable card tradable for CT; shared by the command and the API
    public static class CardUnleash
    {
        public const int NormalCost = 200;
        public const int KarmaCost = 150;
        public const int UltimateCost = 2000;
        public const double KarmaGain = 2;

        public enum Error { None, NotFound, AlreadyTradable, OnExpedition, NotEnoughCt }

        public static int Cost(GameDeck deck, Card card)
        {
            if (card.FromFigure) return UltimateCost;
            return deck.CanCreateAngel() || deck.CanCreateDemon() ? KarmaCost : NormalCost;
        }

        // the user needs Stats and the GameDeck loaded; the cost is set also when CT is missing
        public static (Error Error, int Cost) Apply(User user, Card card)
        {
            if (card == null)
                return (Error.NotFound, 0);

            if (card.IsTradable)
                return (Error.AlreadyTradable, 0);

            if (card.Expedition != CardExpedition.None)
                return (Error.OnExpedition, 0);

            var cost = Cost(user.GameDeck, card);
            if (user.GameDeck.CTCnt < cost)
                return (Error.NotEnoughCt, cost);

            user.Stats.UnleashedCards += 1;
            user.GameDeck.CTCnt -= cost;
            user.GameDeck.Karma += KarmaGain;
            card.IsTradable = true;

            return (Error.None, cost);
        }
    }
}
