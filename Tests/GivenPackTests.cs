using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Modules;
using Xunit;

namespace Artifacts
{
    public class GivenPackTests
    {
        [Theory]
        [InlineData("zwykły", ItemType.RandomBoosterPackSingleE)]
        [InlineData("Zwykly", ItemType.RandomBoosterPackSingleE)]
        [InlineData("DUŻY", ItemType.BigRandomBoosterPackE)]
        [InlineData("duzy", ItemType.BigRandomBoosterPackE)]
        [InlineData("sezon", ItemType.SeasonBoosterPack)]
        [InlineData("sezonowy", ItemType.SeasonBoosterPack)]
        [InlineData("tytuł", ItemType.RandomTitleBoosterPackSingleE)]
        [InlineData("tytul", ItemType.RandomTitleBoosterPackSingleE)]
        public void ParseGivenPackType_KnowsEveryKind(string type, ItemType expected)
            => Assert.Equal(expected, Debug.ParseGivenPackType(type));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("złoty")]
        public void ParseGivenPackType_RejectsUnknown(string type)
            => Assert.Null(Debug.ParseGivenPackType(type));

        [Fact]
        public void NormalAndBigPacks_MatchTheShop_ButComeFromTheDeveloper()
        {
            var normal = Debug.CreateGivenPack(ItemType.RandomBoosterPackSingleE, 0, null, "");
            var shopNormal = ItemType.RandomBoosterPackSingleE.ToBoosterPack();
            Assert.Equal(shopNormal.Name, normal.Name);
            Assert.Equal(2, normal.CardCnt);
            Assert.Equal(shopNormal.ExcludedRarities, normal.ExcludedRarities);
            Assert.True(normal.IsCardFromPackTradable);
            Assert.Equal(0ul, normal.Title);
            Assert.Null(normal.Season);
            Assert.Equal(CardSource.GodIntervention, normal.CardSourceFromPack);

            var big = Debug.CreateGivenPack(ItemType.BigRandomBoosterPackE, 0, null, "");
            Assert.Equal(20, big.CardCnt);
            Assert.Equal(ItemType.BigRandomBoosterPackE.ToBoosterPack().ExcludedRarities, big.ExcludedRarities);
        }

        [Fact]
        public void SeasonPack_KeepsTheSeason()
        {
            var pack = Debug.CreateGivenPack(ItemType.SeasonBoosterPack, 0, "2026-fall", " (Jesień 2026)");
            Assert.Equal("2026-fall", pack.Season);
            Assert.Equal(0ul, pack.Title);
            Assert.Equal(2, pack.CardCnt);
            Assert.Equal("Pakiet kart z sezonu (Jesień 2026)", pack.Name);
        }

        [Fact]
        public void TitlePack_KeepsTheTitle_AndIsNotTradable()
        {
            var pack = Debug.CreateGivenPack(ItemType.RandomTitleBoosterPackSingleE, 1234, null, " (Tytuł)");
            Assert.Equal(1234ul, pack.Title);
            Assert.Null(pack.Season);
            Assert.False(pack.IsCardFromPackTradable);
            Assert.Equal("Pakiet losowych kart z tytułu (Tytuł)", pack.Name);
        }
    }
}
