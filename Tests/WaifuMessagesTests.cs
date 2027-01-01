using System.Net;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    public class WaifuMessagesTests
    {
        [Theory]
        [InlineData(150, 150, "150 punktów doświadczenia do skrzyni!")]
        [InlineData(150, 32, "32 punkty doświadczenia do skrzyni (z 150, skrzynia jest pełna)!")]
        [InlineData(150, 0, "150 punktów doświadczenia, ale skrzynia jest nieaktywna lub pełna i przepadły!")]
        public void LotteryExp_SaysWhatReachedTheChest(int won, int stored, string expected)
        {
            Assert.Equal(expected, Lottery.ExpRewardText(won, stored));
        }

        [Theory]
        [InlineData(DeckPowerStatus.TooManyCards, false, "masz za dużo kart w talii (maksymalnie 8).")]
        [InlineData(DeckPowerStatus.NotEnoughtCards, true, "twój przeciwnik nie ma żadnej aktywnej karty w talii.")]
        [InlineData(DeckPowerStatus.TooLow, false, "masz zbyt słabą talię (12.50).")]
        [InlineData(DeckPowerStatus.TooHigh, true, "twój przeciwnik ma zbyt silną talię (12.50).")]
        public void DeckStatus_NamesTheRealProblem(DeckPowerStatus status, bool opponent, string expected)
        {
            Assert.Equal(expected, Sanakan.Modules.PocketWaifu.DeckStatusMessage(status, 12.5, opponent).Replace(',', '.'));
        }

        [Fact]
        public void ShindenLookups_TellMissingFromOutage()
        {
            Assert.Equal("Nie odnaleziono serii o ID 42!", Sanakan.Modules.PocketWaifu.TitleNotFound(HttpStatusCode.NotFound, 42));
            Assert.Equal("Brak połączenia z Shindenem! Spróbuj ponownie za chwilę.", Sanakan.Modules.PocketWaifu.TitleNotFound(HttpStatusCode.BadGateway, 42));
            Assert.StartsWith("Nie odnaleziono postaci o ID 7!", Sanakan.Modules.PocketWaifu.CharacterNotFound(7));
        }

        [Fact]
        public void WishlistAddRejected_ListsEveryProblem()
        {
            var none = new ulong[0];
            Assert.Equal("Już masz taki wpis na liście życzeń!", Sanakan.Modules.PocketWaifu.WishlistAddRejected(WishlistObjectType.Title, 1, new ulong[] { 5 }, none, none));
            Assert.Equal("Nie odnaleziono serii o ID 42!", Sanakan.Modules.PocketWaifu.WishlistAddRejected(WishlistObjectType.Title, 1, none, new ulong[] { 42 }, none));
            Assert.Equal("Brak połączenia z Shindenem! Spróbuj ponownie za chwilę.", Sanakan.Modules.PocketWaifu.WishlistAddRejected(WishlistObjectType.Title, 1, none, none, new ulong[] { 42 }));
            Assert.Equal("Już masz na liście życzeń ID 1, 2!\nNie odnaleziono serii o ID 3!\nBrak połączenia z Shindenem przy ID 4! Spróbuj ponownie za chwilę.\nNic nie zostało dodane.",
                Sanakan.Modules.PocketWaifu.WishlistAddRejected(WishlistObjectType.Title, 5, new ulong[] { 1, 2 }, new ulong[] { 3 }, new ulong[] { 4 }));
            Assert.Equal("Nie odnaleziono serii o ID 3, 4!", Sanakan.Modules.PocketWaifu.WishlistAddRejected(WishlistObjectType.Title, 2, none, new ulong[] { 3, 4 }, none));
        }

        [Fact]
        public void ExpeditionBlocked_GroupsTheCardsByReason()
        {
            Assert.Equal("@a [1] ta karta nie może się udać na tę wyprawę.\nKarta jest zbyt zmęczona.",
                Sanakan.Modules.PocketWaifu.ExpeditionBlocked("@a", new[] { ("[1]", Expedition.BlockadeReason.Fatigue) }));
            Assert.Equal("@a te karty nie mogą się udać na tę wyprawę, żadna nie została wysłana:\n\nKarta ma zbyt niską relację: [1] [3]\nKarta jest zbyt zmęczona: [2]",
                Sanakan.Modules.PocketWaifu.ExpeditionBlocked("@a", new[] { ("[1]", Expedition.BlockadeReason.Affection), ("[2]", Expedition.BlockadeReason.Fatigue), ("[3]", Expedition.BlockadeReason.Affection) }));
        }

        [Fact]
        public void JoinWithinLimit_UsesTheGivenSeparator()
        {
            var lines = new[] { "a", "b", "c" };
            Assert.Equal("a\nb\nc", Moderator.JoinWithinLimit(lines, 1000, "\n"));
            Assert.Equal("a\nb\n…i jeszcze 1", Moderator.JoinWithinLimit(lines, 1000, "\n", maxEntries: 2));
        }
    }
}
