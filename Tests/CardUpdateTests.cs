using System;
using System.Net;
using System.Threading.Tasks;
using Sanakan.Config.Model;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.ShindenCompat;
using Xunit;

namespace Artifacts
{
    public class CardUpdateTests
    {
        private static ShindenClient Client(SeasonShindenStub stub)
            => ShindenClient.Create(new ConfigShinden { Token = "token", UserAgent = "tests", Marmolade = "marmolade" }, null, stub, TimeSpan.FromSeconds(5));

        [Fact]
        public async Task CharacterGoneFromShinden_MarksCardUniqueAndSaysRetryWontHelp()
        {
            var card = new Card { Character = 44484, Unique = false };

            var ex = await Assert.ThrowsAsync<CharacterInfoException>(() => card.Update(null, Client(new SeasonShindenStub())));

            Assert.True(ex.NotFound);
            Assert.True(card.Unique);
            Assert.Equal("Couldn't get card info! Character 44484: 404 NotFound", ex.Message);
            Assert.Equal("tej postaci nie ma na Shindenie, więc karty nie da się zaktualizować.", Sanakan.Modules.PocketWaifu.CardUpdateFailed(ex));
        }

        [Fact]
        public async Task CustomCharacter_IsNotOnShinden()
        {
            var card = new Card { Character = CustomCharacters.IdStart + 1, Unique = true };

            var ex = await Assert.ThrowsAsync<CharacterInfoException>(() => card.Update(null, new ShindenClient(null)));

            Assert.True(ex.NotFound);
            Assert.True(card.Unique);
            Assert.Contains("nie ma na Shindenie", Sanakan.Modules.PocketWaifu.CardUpdateFailed(ex));
        }

        [Fact]
        public async Task ShindenDown_KeepsCardAndAsksToRetry()
        {
            var card = new Card { Character = 44484, Unique = false };

            var ex = await Assert.ThrowsAsync<CharacterInfoException>(() => card.Update(null, Client(new SeasonShindenStub { Down = true })));

            Assert.False(ex.NotFound);
            Assert.False(card.Unique);
            Assert.Equal("Couldn't get card info! Character 44484: 500 InternalServerError", ex.Message);
            Assert.Equal("nie udało się zaktualizować karty. Spróbuj ponownie za chwilę.", Sanakan.Modules.PocketWaifu.CardUpdateFailed(ex));
        }

        [Fact]
        public void OtherFailures_AskToRetry()
            => Assert.Equal("nie udało się zaktualizować karty. Spróbuj ponownie za chwilę.", Sanakan.Modules.PocketWaifu.CardUpdateFailed(new InvalidOperationException()));
    }
}
