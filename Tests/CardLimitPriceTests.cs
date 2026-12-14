using Sanakan.Database.Models;
using Sanakan.Extensions;
using Xunit;

namespace Artifacts
{
    public class CardLimitPriceTests
    {
        // the formula used before the doubled tiers, kept to check that prices below 7000 did not change
        private static long OldPrice(long maxNumberOfCards, long count)
        {
            long price = 0;
            var basePrice = 120;
            var f = maxNumberOfCards % 1000;
            var b = maxNumberOfCards / 1000;
            var maxOldPriceCnt = 10 - (f / 100);
            var bExp = (b - 1) * 0.2m;
            var oldPriceCnt = count;

            if (count >= maxOldPriceCnt)
            {
                oldPriceCnt = maxOldPriceCnt;
                count -= maxOldPriceCnt;
            }
            else count = 0;

            price = (long)((oldPriceCnt * basePrice) * ((b + bExp) * b));
            var rmCnt = count / 10;
            for (var i = 1; i < rmCnt + 1; i++)
            {
                bExp = (++b - 1) * 0.2m;
                price += (long)((10 * basePrice) * ((b + bExp) * b));
            }

            if (count > 0)
            {
                bExp = (++b - 1) * 0.2m;
                price += (long)(((count - (rmCnt * 10)) * basePrice) * ((b + bExp) * b));
            }

            return price;
        }

        [Fact]
        public void BulkPurchaseAcrossTwoTiers_HasCorrectPrice()
        {
            var deck = new GameDeck { MaxNumberOfCards = 1900 };
            Assert.Equal(6624, deck.CalculatePriceOfIncMaxCardCount(12));
            Assert.Equal(1900, deck.MaxNumberOfCards);
        }

        [Fact]
        public void PricesBelow7000_AreUnchanged()
        {
            for (long limit = 1000; limit < 7000; limit += 100)
                for (var count = 1; count <= 20 && limit + 100 * count <= 7000; count++)
                    Assert.Equal(OldPrice(limit, count), new GameDeck { MaxNumberOfCards = limit }.CalculatePriceOfIncMaxCardCount(count));
        }

        [Fact]
        public void From7000To10000_PricesAreDoubled()
        {
            for (long limit = 7000; limit < 10000; limit += 100)
                Assert.Equal(2 * OldPrice(limit, 1), UserExtension.PriceOfCardLimitStep(limit));

            Assert.Equal(13776, UserExtension.PriceOfCardLimitStep(7000));
            Assert.Equal(22896, UserExtension.PriceOfCardLimitStep(9900));
            Assert.Equal(34800 + 50400 + 2 * (68880 + 90240 + 114480), new GameDeck { MaxNumberOfCards = 5000 }.CalculatePriceOfIncMaxCardCount(50));
        }

        [Fact]
        public void From10000_EveryStepDoublesThePreviousOne()
        {
            Assert.Equal(2 * 22896, UserExtension.PriceOfCardLimitStep(10000));
            for (long limit = 10100; limit <= 14000; limit += 100)
                Assert.Equal(2 * UserExtension.PriceOfCardLimitStep(limit - 100), UserExtension.PriceOfCardLimitStep(limit));
        }

        [Fact]
        public void HugePrices_StopAtLongMaxValue()
        {
            Assert.Equal(long.MaxValue, UserExtension.PriceOfCardLimitStep(20000));
            Assert.Equal(long.MaxValue, UserExtension.PriceOfCardLimitStep(1_000_000));
            Assert.Equal(long.MaxValue, new GameDeck { MaxNumberOfCards = 14500 }.CalculatePriceOfIncMaxCardCount(20));
            Assert.True(UserExtension.PriceOfCardLimitStep(14600) > 0);
        }

        [Fact]
        public void EveryAllowedBulkSize_MatchesSinglePurchasesAcrossTiers()
        {
            for (long limit = 1000; limit <= 12000; limit += 100)
            {
                var bulkDeck = new GameDeck { MaxNumberOfCards = limit };
                var singleDeck = new GameDeck { MaxNumberOfCards = limit };
                long price = 0;
                for (var count = 1; count <= 20; count++)
                {
                    price += singleDeck.CalculatePriceOfIncMaxCardCount(1);
                    singleDeck.MaxNumberOfCards += 100;
                    Assert.Equal(price, bulkDeck.CalculatePriceOfIncMaxCardCount(count));
                }
            }
        }
    }
}
