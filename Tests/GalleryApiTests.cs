using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Config.Model;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    public class GalleryApiTests : IDisposable
    {
        private const ulong DiscordId = 97101;
        private const ulong ShindenId = 97888;

        private readonly string _path = Path.Combine(Path.GetTempPath(), $"sanakan-gallery-api-{Guid.NewGuid():N}.db");
        private readonly FakeConfig _config = new FakeConfig();
        // cache entries expire relative to the real clock
        private readonly FixedTime _time = new FixedTime { Value = DateTime.Now };
        private TagHelper _tags;

        public GalleryApiTests()
        {
            _config.Model.DatabaseProvider = DatabaseProvider.Sqlite;
            _config.Model.ConnectionString = $"Data Source={_path}";
            using var db = new DatabaseContext(_config);
            db.EnsureReady();
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch (IOException) { }
        }

        // every card is in the gallery except each tenth; card ids follow i + 1
        private async Task SeedAsync(int cards, int galleryLimit, string order = null, bool blacklisted = false)
        {
            using (var tagDb = new DatabaseContext(_config))
                _tags = await TagHelper.CreateAsync(tagDb, _time);

            using var db = new DatabaseContext(_config);
            var user = new User().Default(DiscordId, _time.Now());
            user.Shinden = ShindenId;
            user.IsBlacklisted = blacklisted;
            user.GameDeck.CardsInGallery = galleryLimit;
            user.GameDeck.GalleryOrderedIds = order;
            db.Users.Add(user);
            db.SaveChanges();

            var gallery = db.Tags.Single(x => x.Id == _tags.GetTagId(TagType.Gallery));
            for (int i = 0; i < cards; i++)
            {
                db.Cards.Add(new Card
                {
                    Id = (ulong)(i + 1), GameDeckId = DiscordId, Name = $"Card {i}", Title = "t", Image = "https://img/x.jpg",
                    Character = (ulong)(1000 + i % 50), Rarity = (Rarity)(i % 8), Quality = Quality.Broken, BorderOverflow = i % 3,
                    Health = 50, Attack = 20, Defence = 10, CreationDate = _time.Now(), Source = CardSource.Activity,
                    Tags = i % 10 == 9 ? new List<Tag>() : new List<Tag> { gallery },
                });
            }
            db.SaveChanges();
        }

        private WaifuController NewController() => ControllerHarness.Attach(new WaifuController(null,
            new Waifu(null, null, null, new ListLogger(), null, null, null, _time, null, null, _config), new FakeExecutor(), _tags, _config, _time,
            null, null, new Expedition(_time), null));

        private List<ulong> ExpectedGallery()
        {
            using var db = new DatabaseContext(_config);
            var deck = db.GameDecks.AsNoTracking().Include(x => x.Cards).ThenInclude(x => x.Tags).Single(x => x.Id == DiscordId);
            return deck.GetGalleryCardsInDisplayOrder(_tags.GetTagId(TagType.Gallery)).Select(x => x.Id).ToList();
        }

        [Fact]
        public async Task ProfileAndEndpoint_PutThePlayersOrderFirst()
        {
            await SeedAsync(40, 30, "17 2 999 5");

            var profile = (await NewController().GetUserWaifuProfileAsync(ShindenId)).Value;
            var page = (await NewController().GetUserGalleryAsync(ShindenId, 0, 100)).Value;

            var expected = ExpectedGallery();
            Assert.Equal(30, expected.Count);
            Assert.Equal(new ulong[] { 17, 2, 5 }, expected.Take(3));
            Assert.Equal(expected, profile.Gallery.Select(x => x.Id));
            Assert.False(profile.GalleryTruncated);
            Assert.Equal(36, profile.CardsTaggedAsGalleryCount);
            Assert.Equal(30, page.TotalCards);
            Assert.Equal(expected, page.Cards.Select(x => x.Id));
            Assert.All(page.Cards, x => Assert.Equal(ShindenId, x.ShindenId));
        }

        [Fact]
        public async Task Endpoint_PagesTheGallery()
        {
            await SeedAsync(40, 30, "17 2");
            var expected = ExpectedGallery();

            var first = (await NewController().GetUserGalleryAsync(ShindenId, 0, 7)).Value;
            var second = (await NewController().GetUserGalleryAsync(ShindenId, 7, 7)).Value;
            var past = (await NewController().GetUserGalleryAsync(ShindenId, 100, 7)).Value;

            Assert.Equal(expected.Take(7), first.Cards.Select(x => x.Id));
            Assert.Equal(expected.Skip(7).Take(7), second.Cards.Select(x => x.Id));
            Assert.Empty(past.Cards);
            Assert.Equal(30, past.TotalCards);
        }

        [Fact]
        public async Task OverAThousand_ProfileIsCut_AndTheEndpointContinues()
        {
            await SeedAsync(1120, 1005, "1108 3");
            var expected = ExpectedGallery();
            Assert.Equal(1005, expected.Count);

            var profile = (await NewController().GetUserWaifuProfileAsync(ShindenId)).Value;
            var rest = (await NewController().GetUserGalleryAsync(ShindenId, (uint)WaifuController.MaxProfileGalleryCards, 100)).Value;

            Assert.True(profile.GalleryTruncated);
            Assert.Equal(WaifuController.MaxProfileGalleryCards, profile.Gallery.Count);
            Assert.Equal(expected.Take(WaifuController.MaxProfileGalleryCards), profile.Gallery.Select(x => x.Id));
            Assert.Equal(expected.Skip(WaifuController.MaxProfileGalleryCards), rest.Cards.Select(x => x.Id));
            Assert.Equal(1005, rest.TotalCards);
        }

        [Fact]
        public async Task Endpoint_UnknownIs404_BlacklistedIs403()
        {
            await SeedAsync(5, 10, blacklisted: true);

            Assert.Equal(404, (await NewController().GetUserGalleryAsync(12345, 0, 10)).Result.StatusOf());
            Assert.Equal(403, (await NewController().GetUserGalleryAsync(ShindenId, 0, 10)).Result.StatusOf());
        }
    }
}
