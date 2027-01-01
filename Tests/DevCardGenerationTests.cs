using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.ShindenCompat;
using Xunit;

namespace Artifacts
{
    // dev gcards and rozdajm draw cards as if from big packs, straight into the deck without loading it
    public class DevCardGenerationTests : IDisposable
    {
        private const ulong Bot = Sanakan.Services.AccountMove.BotAccount, Player = 10;
        private const ulong Wished = CustomCharacters.IdStart + 1, Other = CustomCharacters.IdStart + 2;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();

        public void Dispose() => _h.Dispose();

        private async Task SeedAsync()
        {
            using var db = await _h.CreateAsync();
            // the bot's account is created with the database
            Assert.True(db.Users.Any(x => x.Id == Bot));
            db.Cards.Add(new Card { Id = 501, GameDeckId = Bot, Character = 501, Name = "stara", Rarity = Rarity.A, Tags = new List<Tag>(), CreationDate = new DateTime(2026, 1, 1) });
            var player = new User().Default(Player, _h.Time.Now());
            player.GameDeck.Wishes.Add(new WishlistObject { Type = WishlistObjectType.Character, ObjectId = Wished, ObjectName = "x", Entry = WishlistEntryType.Normal });
            db.Users.Add(player);
            await db.SaveChangesAsync();

            _h.Pool.Add((Wished, "Postać"));
            _h.Pool.Add((Other, "Postać"));
        }

        private List<Card> Cards(ulong user)
        {
            using var db = _h.Open();
            return db.Cards.AsNoTracking().Where(x => x.GameDeckId == user).ToList();
        }

        [Fact]
        public async Task Gcards_GivesTheBotCheatCards_FromBigPacks_WithoutListingThem()
        {
            await SeedAsync();

            var reply = await _h.RunDebugAsync(Player, x => x.GenerateCardsAsync(Bot, 45));

            Assert.Equal("Wygenerowano 45 kart dla bota.", reply);
            var generated = Cards(Bot).Where(x => x.Id != 501).ToList();
            Assert.Equal(45, generated.Count);
            Assert.All(generated, x => Assert.Equal(CardSource.GodIntervention, x.Source));
            Assert.DoesNotContain(generated, x => x.Rarity == Rarity.SS || x.Rarity == Rarity.S || x.Rarity == Rarity.SSS);
        }

        [Fact]
        public async Task Gcards_RemovesTheDrawnCharacterFromTheWishlist()
        {
            await SeedAsync();

            await _h.RunDebugAsync(Player, x => x.GenerateCardsAsync(Player, 20));

            Assert.Equal(20, Cards(Player).Count);
            using var db = _h.Open();
            Assert.Equal(Cards(Player).Any(x => x.Character == Wished) ? 0 : 1, db.Wishes.Count(x => x.GameDeckId == Player));
        }

        [Fact]
        public async Task Gcards_CopiesTheWishlistCounts()
        {
            await SeedAsync();
            using (var db = _h.Open())
            {
                db.WishlistCountData.RemoveRange(db.WishlistCountData.Where(x => x.Id == Wished || x.Id == Other));
                db.WishlistCountData.Add(new Sanakan.Database.Models.Analytics.WishlistCount { Id = Wished, Name = "x", Count = 7, ACount = 3 });
                await db.SaveChangesAsync();
            }

            await _h.RunDebugAsync(Player, x => x.GenerateCardsAsync(Bot, 30));

            var generated = Cards(Bot).Where(x => x.Id != 501).ToList();
            Assert.Contains(generated, x => x.Character == Wished);
            Assert.All(generated.Where(x => x.Character == Wished), x => Assert.Equal((7, 3), (x.WhoWantsCount, x.AWhoWantsCount)));
            Assert.All(generated.Where(x => x.Character == Other), x => Assert.Equal((0, 0), (x.WhoWantsCount, x.AWhoWantsCount)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(Sanakan.Modules.Debug.MaxGeneratedCards + 1)]
        public async Task Gcards_RejectsTheWrongCount(int count)
        {
            await SeedAsync();

            Assert.StartsWith("Liczba kart musi być", await _h.RunDebugAsync(Player, x => x.GenerateCardsAsync(Bot, count)));
            Assert.Single(Cards(Bot));
        }

        [Fact]
        public async Task Gcards_DoesNotCreateAnUnknownUser()
        {
            await SeedAsync();

            Assert.Equal("Nie ma użytkownika o id 77.", await _h.RunDebugAsync(Player, x => x.GenerateCardsAsync(77, 5)));
            using var db = _h.Open();
            Assert.False(db.Users.Any(x => x.Id == 77));
        }

        [Fact]
        public async Task GiveawayGeneration_MarksTheCardsAsGiveaway()
        {
            await SeedAsync();
            var waifu = new Sanakan.Services.PocketWaifu.Waifu(null, null, null, new ListLogger(), null, null, null, _h.Time, _h.Shinden, _h.Tags, _h.Config);
            var module = new Sanakan.Modules.Debug(waifu, null, null, null, _h.Config, null, null, _h.Time, null, null, null, null, _h.Shinden, null) { Config = _h.Config };

            Assert.Equal(3, await module.GenerateCardsForAsync(Bot, 3, CardSource.Giveaway));

            Assert.Equal(3, Cards(Bot).Count(x => x.Source == CardSource.Giveaway));
            Assert.Equal("Rozdawanie", CardSource.Giveaway.GetString());
        }

        [Fact]
        public void BotStandIn_PrefersArtOrTheMostWanted()
        {
            Card NewCard(ulong id, int wanted, string art = null) => new Card { Id = id, WhoWantsCount = wanted, CustomImage = art };

            Assert.Null(Sanakan.Services.Profile.BotStandInWaifu(new[] { NewCard(1, 0), NewCard(2, 0) }));
            Assert.Equal(2ul, Sanakan.Services.Profile.BotStandInWaifu(new[] { NewCard(1, 0), NewCard(2, 0, "art.png") }).Id);

            var many = Enumerable.Range(1, 30).Select(x => NewCard((ulong)x, x)).ToList();
            for (int i = 0; i < 50; i++)
                Assert.InRange(Sanakan.Services.Profile.BotStandInWaifu(many).Id, 21ul, 30ul);
        }

        // the Discord profile image and the site read the same render data
        [Theory]
        [InlineData(Bot, true)]
        [InlineData(Player, false)]
        public async Task ProfileData_OnlyTheBotGetsAStandInWaifu(ulong id, bool expected)
        {
            var user = new User().Default(id, _h.Time.Now());
            user.GameDeck.Cards.Add(new Card { Id = 1, Character = 5, Name = "a", Title = "b", Rarity = Rarity.A, CustomImage = "art.png", Tags = new List<Tag>() });
            user.GameDeck.Cards.Add(new Card { Id = 2, Character = 6, Name = "c", Title = "d", Rarity = Rarity.A, Tags = new List<Tag>() });
            var profile = new Sanakan.Services.Profile(null, null, new Sanakan.Services.ImageProcessing(null, new Sanakan.Services.PocketWaifu.TagIcon(7, "galeria", "x"), true),
                new ListLogger(), new FakeConfig(), _h.Time, null);

            var data = await profile.GetLayeredDataAsync(user, Sanakan.Services.Profiles.ProfileCatalog.Default(), null, 0);

            Assert.Equal(expected ? 1ul : (ulong?)null, data.Waifu?.Id);
        }
    }
}
