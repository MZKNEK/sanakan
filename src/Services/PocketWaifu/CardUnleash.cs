#pragma warning disable 1591

using System.Collections.Generic;
using System.Linq;
using Sanakan.Database.Models;
using Sanakan.Extensions;

namespace Sanakan.Services.PocketWaifu
{
    // wyzwól: makes untradable cards tradable for CT; shared by the command and the API
    public static class CardUnleash
    {
        public const int NormalCost = 200;
        public const int KarmaCost = 150;
        public const int UltimateCost = 2000;
        public const double KarmaGain = 2;

        public enum Error { None, NotFound, AlreadyTradable, OnExpedition, NotEnoughCt }

        public sealed record Result(Error Error, int Cost, ulong FailedId, IReadOnlyList<Card> Cards);

        public static int Cost(GameDeck deck, Card card)
        {
            if (card.FromFigure) return UltimateCost;
            return deck.CanCreateAngel() || deck.CanCreateDemon() ? KarmaCost : NormalCost;
        }

        // all or nothing: any refused card (FailedId) or missing CT leaves everything unchanged;
        // the cost is summed card by card, as the karma gained on each one can change the next one's price;
        // the user needs Stats and the GameDeck with the requested cards loaded; the cost is set also when CT is missing
        public static Result Apply(User user, IEnumerable<ulong> wids)
        {
            var cards = new List<Card>();
            foreach (var wid in wids.Distinct())
            {
                var card = user.GameDeck.Cards.FirstOrDefault(x => x.Id == wid);
                var error = card == null ? Error.NotFound
                    : card.IsTradable ? Error.AlreadyTradable
                    : card.Expedition != CardExpedition.None ? Error.OnExpedition
                    : Error.None;

                if (error != Error.None)
                    return new Result(error, 0, wid, cards);

                cards.Add(card);
            }

            if (cards.Count < 1)
                return new Result(Error.NotFound, 0, 0, cards);

            var after = new GameDeck { Karma = user.GameDeck.Karma };
            var cost = 0;
            foreach (var card in cards)
            {
                cost += Cost(after, card);
                after.Karma += KarmaGain;
            }

            if (user.GameDeck.CTCnt < cost)
                return new Result(Error.NotEnoughCt, cost, 0, cards);

            user.Stats.UnleashedCards += cards.Count;
            user.GameDeck.CTCnt -= cost;
            user.GameDeck.Karma = after.Karma;
            foreach (var card in cards)
                card.IsTradable = true;

            return new Result(Error.None, cost, 0, cards);
        }
    }
}
