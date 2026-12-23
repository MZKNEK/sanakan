using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Cache;
using Sanakan.Services.Executor;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat.Models;
using Xunit;

namespace Artifacts
{
    public class SeasonPackApiTests : IDisposable
    {
        private const ulong DiscordId = 93001;
        private const ulong ShindenId = 94001;
        private const string PackName = "Pakiet sezonowy ze strony";

        private readonly SqliteConnection _connection = new SqliteConnection("Data Source=:memory:");
        private readonly FakeExecutor _executor = new FakeExecutor { RunImmediately = true };
        private readonly FixedTime _time = new FixedTime { Value = new DateTime(2026, 11, 7, 12, 0, 0) };
        private readonly SeasonShindenStub _shinden = new SeasonShindenStub { Current = SeasonShindenStub.Season(2026, "fall", 15) };

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly SqliteConnection _connection;
            public TestDatabase(SqliteConnection connection) : base(new FakeConfig()) => _connection = connection;
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection);
        }

        private sealed class TestController : WaifuController
        {
            private readonly Func<DatabaseContext> _factory;
            public TestController(IExecutor executor, ISystemTime time, Sanakan.Services.Shinden shinden, Func<DatabaseContext> factory)
                : base(null, null, executor, null, new FakeConfig(), time, shinden, null, null, null) => _factory = factory;
            protected override DatabaseContext CreateDatabaseContext() => _factory();
        }

        public SeasonPackApiTests()
        {
            _connection.Open();
            Sanakan.Database.SqliteText.RegisterPow(_connection);
            using var db = Open();
            db.Database.EnsureCreated();
            var user = new User().Default(DiscordId, _time.Now());
            user.Shinden = ShindenId;
            db.Users.Add(user);
            db.SaveChanges();
        }

        public void Dispose()
        {
            _connection.Dispose();
        }

        private TestDatabase Open() => new TestDatabase(_connection);

        private TestController Controller() => ControllerHarness.Attach(new TestController(_executor, _time, _shinden.Service(_time), Open));

        private static List<CardBoosterPack> SeasonPacks(string season = null) => new List<CardBoosterPack>
        {
            new CardBoosterPack { Name = PackName, Count = 2, Pool = new BoosterPackPool { Type = CardsPoolType.Season, Season = season } },
        };

        private List<BoosterPack> SavedPacks()
        {
            using var db = Open();
            return db.BoosterPacks.AsQueryable().Where(x => x.GameDeckId == DiscordId && x.Name == PackName).ToList();
        }

        [Fact]
        public async Task SeasonPoolWithoutKey_GetsCurrentSeason()
        {
            var res = await Controller().GiveShindenUserAPacksAsync(ShindenId, SeasonPacks(), $"key-{Guid.NewGuid():N}");

            Assert.IsType<UserWithToken>(res.Value);
            var pack = Assert.Single(SavedPacks());
            Assert.Equal("2026-autumn", pack.Season);
            Assert.Equal(0ul, pack.Title);
            Assert.Equal(CardsPoolType.Season, UserBoosterPack.From(pack, 1).Pool);
        }

        [Fact]
        public async Task SeasonPoolWithKey_GetsThatSeasonFromShinden()
        {
            _shinden.Seasons["2026-summer"] = SeasonShindenStub.Season(2026, "summer", 16);

            var res = await Controller().GiveShindenUserAPacksAsync(ShindenId, SeasonPacks(" 2026-SUMMER "), $"key-{Guid.NewGuid():N}");

            Assert.IsType<UserWithToken>(res.Value);
            Assert.Equal("2026-summer", Assert.Single(SavedPacks()).Season);
        }

        [Fact]
        public async Task SeasonShindenDoesNotHave_Returns404AndAddsNothing()
        {
            var res = await Controller().GiveShindenUserAPacksAsync(ShindenId, SeasonPacks("2019-winter"), $"key-{Guid.NewGuid():N}");

            Assert.Equal(404, res.StatusOf());
            Assert.Empty(SavedPacks());
            Assert.Empty(_executor.Added);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("2026-summer")]
        public async Task ShindenDown_Returns503AndAddsNothing(string season)
        {
            _shinden.Down = true;

            var res = await Controller().GiveShindenUserAPacksAsync(ShindenId, SeasonPacks(season), $"key-{Guid.NewGuid():N}");

            Assert.Equal(503, res.StatusOf());
            Assert.Empty(SavedPacks());
        }

        [Fact]
        public async Task OtherPools_DoNotTouchSeasons()
        {
            var packs = new List<CardBoosterPack> { new CardBoosterPack { Name = PackName, Count = 1, Pool = new BoosterPackPool { Type = CardsPoolType.Title, TitleId = 5, Season = "2026-autumn" } } };

            var res = await Controller().GiveShindenUserAPacksAsync(ShindenId, packs, $"key-{Guid.NewGuid():N}");

            Assert.IsType<UserWithToken>(res.Value);
            var pack = Assert.Single(SavedPacks());
            Assert.Null(pack.Season);
            Assert.Equal(5ul, pack.Title);
            Assert.Equal(0, _shinden.Requests);
        }
    }
}
