using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.Executor;
using Sanakan.Services.Time;
using Xunit;

namespace Artifacts
{
    public class IdempotencyTests : IDisposable
    {
        private const ulong DiscordId = 91001;
        private const ulong ShindenId = 92001;
        private const ulong OtherDiscordId = 91002;
        private const ulong OtherShindenId = 92002;
        // new users start with their own pack
        private const string RewardName = "Nagroda";

        private readonly SqliteConnection _connection = new SqliteConnection("Data Source=:memory:");
        private readonly FakeExecutor _executor = new FakeExecutor();
        private readonly FixedTime _time = new FixedTime();
        private bool _failSave;

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly SqliteConnection _connection;
            private readonly IdempotencyTests _owner;
            public TestDatabase(SqliteConnection connection, IdempotencyTests owner) : base(new FakeConfig())
            {
                _connection = connection;
                _owner = owner;
            }
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection);

            public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            {
                if (_owner._failSave)
                    throw new DbUpdateException("save failed");
                return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            }
        }

        private sealed class TestController : WaifuController
        {
            private readonly Func<DatabaseContext> _factory;
            private readonly Func<List<BoosterPack>, List<Card>> _draw;
            private readonly ConcurrentQueue<Func<Task>> _background;
            private readonly ConcurrentQueue<ulong> _images;
            public TestController(IExecutor executor, ISystemTime time, Func<DatabaseContext> factory, Func<List<BoosterPack>, List<Card>> draw,
                ConcurrentQueue<Func<Task>> background, ConcurrentQueue<ulong> images)
                : base(null, null, executor, null, new FakeConfig(), time, null, null, null, null)
            {
                _factory = factory;
                _draw = draw;
                _background = background;
                _images = images;
            }
            protected override DatabaseContext CreateDatabaseContext() => _factory();
            protected override Task<List<Card>> DrawCardsAsync(List<BoosterPack> packs, CharacterPoolType poolType) => Task.FromResult(_draw(packs));
            protected override void RunInBackground(Func<Task> work) => _background.Enqueue(work);
            protected override void QueueNewCardImages(List<Card> cards) => cards.ForEach(x => _images.Enqueue(x.Id));
        }

        private readonly ConcurrentQueue<ulong> _queuedImages = new ConcurrentQueue<ulong>();

        // the draw runs in the background, the test decides when
        private readonly ConcurrentQueue<Func<Task>> _background = new ConcurrentQueue<Func<Task>>();

        private async Task RunBackgroundAsync()
        {
            while (_background.TryDequeue(out var work))
                await work();
        }

        private int _drawCalls;
        private bool _drawFails;

        private List<Card> Draw(List<BoosterPack> packs)
        {
            Interlocked.Increment(ref _drawCalls);
            if (_drawFails)
                return null;

            return packs.SelectMany(p => Enumerable.Range(0, p.CardCnt)).Select(i => new Card
            {
                Character = 700UL + (ulong)i, Name = "Character", Rarity = Rarity.E, Dere = Dere.Deredere,
                Source = CardSource.Api, Tags = new List<Tag>(),
            }).ToList();
        }

        public IdempotencyTests()
        {
            _connection.Open();
            Sanakan.Database.SqliteText.RegisterPow(_connection);
            using var db = Open();
            db.Database.EnsureCreated();
            foreach (var (discord, shinden) in new[] { (DiscordId, ShindenId), (OtherDiscordId, OtherShindenId) })
            {
                var user = new User().Default(discord, _time.Now());
                user.Shinden = shinden;
                db.Users.Add(user);
            }
            db.SaveChanges();
        }

        public void Dispose() => _connection.Dispose();

        private TestDatabase Open() => new TestDatabase(_connection, this);

        private TestController Controller() => ControllerHarness.Attach(new TestController(_executor, _time, Open, Draw, _background, _queuedImages));

        private static string NewKey() => $"shinden-waifu-{Guid.NewGuid():N}";

        private static List<CardBoosterPack> Packs(int count = 2) => new List<CardBoosterPack>
        {
            new CardBoosterPack { Name = RewardName, Count = count },
        };

        private int PackCount(ulong discordId)
        {
            using var db = Open();
            return db.BoosterPacks.AsQueryable().Count(x => x.GameDeckId == discordId && x.Name == RewardName);
        }

        private int RecordCount()
        {
            using var db = Open();
            return db.IdempotencyRecords.AsQueryable().Count();
        }

        private async Task<ActionResult<UserWithToken>> Send(string key, ulong shindenId = ShindenId, int count = 2, TestController controller = null)
            => await (controller ?? Controller()).GiveShindenUserAPacksAsync(shindenId, Packs(count), key);

        private async Task RunQueuedAsync()
        {
            await RunBackgroundAsync();
            IExecutable task;
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!_executor.Added.TryDequeue(out task))
            {
                Assert.True(DateTime.UtcNow < deadline, "nothing was queued");
                await Task.Delay(10);
            }

            try { await task.ExecuteAsync(new EmptyServiceProvider()); }
            catch (Exception) { }
        }

        private static bool Replayed(TestController controller)
            => controller.Response.Headers.TryGetValue(Idempotency.ReplayedHeader, out var value) && value == "true";

        [Fact]
        public async Task FirstRequest_AddsPacksAfterSave()
        {
            _executor.RunImmediately = true;
            var controller = Controller();

            var res = await Send(NewKey(), controller: controller);

            Assert.IsType<UserWithToken>(res.Value);
            Assert.False(Replayed(controller));
            Assert.Equal(1, PackCount(DiscordId));
            Assert.Equal(1, RecordCount());
        }

        // the response carries the player row and the deck row for the token, not the collections
        [Fact]
        public async Task Response_HasTheUserWithoutCollections_AndTheToken()
        {
            _executor.RunImmediately = true;
            var controller = Controller();
            controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Webpage, "Shinden") }, "test"));

            var res = await Send(NewKey(), controller: controller);

            Assert.Equal(DiscordId, res.Value.User.Id);
            Assert.Equal(ShindenId, res.Value.User.Shinden);
            Assert.NotNull(res.Value.User.GameDeck);
            Assert.Null(res.Value.User.GameDeck.Cards);
            Assert.Null(res.Value.User.GameDeck.BoosterPacks);
            Assert.False(string.IsNullOrEmpty(res.Value.Token));
        }

        [Fact]
        public async Task Replay_DoesNotAddPacksAgain()
        {
            _executor.RunImmediately = true;
            var key = NewKey();
            await Send(key);

            var controller = Controller();
            var res = await Send(key, controller: controller);

            Assert.IsType<UserWithToken>(res.Value);
            Assert.Equal(DiscordId, res.Value.User.Id);
            Assert.True(Replayed(controller));
            Assert.Equal(1, PackCount(DiscordId));
            Assert.Single(_executor.Added);
        }

        [Fact]
        public async Task RetryWhileRunning_Returns409_ThenReplay()
        {
            var key = NewKey();
            var first = Send(key);

            var running = await Send(key);
            Assert.Equal(409, running.StatusOf());

            await RunQueuedAsync();
            Assert.IsType<UserWithToken>((await first).Value);

            var controller = Controller();
            var replay = await Send(key, controller: controller);
            Assert.IsType<UserWithToken>(replay.Value);
            Assert.True(Replayed(controller));
            Assert.Equal(1, PackCount(DiscordId));
        }

        [Fact]
        public async Task SameKey_OtherShindenUser_Returns422()
        {
            _executor.RunImmediately = true;
            var key = NewKey();
            await Send(key);

            var res = await Send(key, OtherShindenId);

            Assert.Equal(422, res.StatusOf());
            Assert.Equal(0, PackCount(OtherDiscordId));
        }

        [Fact]
        public async Task SameKey_OtherShindenUserWhileRunning_Returns422()
        {
            var key = NewKey();
            var first = Send(key);

            Assert.Equal(422, (await Send(key, OtherShindenId)).StatusOf());

            await RunQueuedAsync();
            await first;
        }

        [Fact]
        public async Task SameKey_DifferentBody_Returns422()
        {
            _executor.RunImmediately = true;
            var key = NewKey();
            await Send(key, count: 2);

            Assert.Equal(422, (await Send(key, count: 3)).StatusOf());
            Assert.Equal(1, PackCount(DiscordId));
        }

        [Theory]
        [InlineData("")]
        [InlineData("klucz z spacją")]
        [InlineData("zażółć")]
        public async Task InvalidKey_Returns400(string key)
        {
            var res = await Send(key);

            Assert.Equal(400, res.StatusOf());
            Assert.Empty(_executor.Added);
        }

        [Fact]
        public async Task TooLongKey_Returns400()
        {
            Assert.Equal(400, (await Send(new string('a', Idempotency.MaxKeyLength + 1))).StatusOf());
            Assert.True(Idempotency.IsValidKey(new string('a', Idempotency.MaxKeyLength)));
        }

        [Fact]
        public async Task UnknownUser_Returns404_AndKeyStaysFree()
        {
            var key = NewKey();
            Assert.Equal(404, (await Send(key, 99999)).StatusOf());

            _executor.RunImmediately = true;
            Assert.IsType<UserWithToken>((await Send(key)).Value);
            Assert.Equal(1, PackCount(DiscordId));
        }

        [Fact]
        public async Task QueueFull_Returns503_AndKeyStaysFree()
        {
            var key = NewKey();
            _executor.Accept = false;
            Assert.Equal(503, (await Send(key)).StatusOf());

            _executor.Accept = true;
            _executor.RunImmediately = true;
            Assert.IsType<UserWithToken>((await Send(key)).Value);
            Assert.Equal(1, PackCount(DiscordId));
        }

        [Fact]
        public async Task FailedSave_Returns500_NothingSaved_AndKeyStaysFree()
        {
            var key = NewKey();
            var first = Send(key);
            _failSave = true;
            await RunQueuedAsync();
            _failSave = false;

            Assert.Equal(500, (await first).StatusOf());
            Assert.Equal(0, PackCount(DiscordId));
            Assert.Equal(0, RecordCount());

            _executor.RunImmediately = true;
            Assert.IsType<UserWithToken>((await Send(key)).Value);
            Assert.Equal(1, PackCount(DiscordId));
        }

        [Fact]
        public async Task WithoutKey_Returns400_AndAddsNothing()
        {
            _executor.RunImmediately = true;

            Assert.Equal(400, (await Send(null)).StatusOf());
            Assert.Empty(_executor.Added);
            Assert.Equal(0, PackCount(DiscordId));
        }

        [Fact]
        public async Task ExpiredKey_AddsPacksAgain()
        {
            _executor.RunImmediately = true;
            var key = NewKey();
            await Send(key);

            _time.Value += Idempotency.Retention + TimeSpan.FromMinutes(1);
            var controller = Controller();
            Assert.IsType<UserWithToken>((await Send(key, controller: controller)).Value);

            Assert.False(Replayed(controller));
            Assert.Equal(2, PackCount(DiscordId));
            Assert.Equal(1, RecordCount());
        }

        private async Task<ActionResult<BoosterPackOpenStatus>> SendOpen(string key, ulong shindenId = ShindenId, int count = 1, TestController controller = null)
            => await (controller ?? Controller()).GiveShindenUserAPacksAndOpenAsync(shindenId, Packs(count), key);

        private static BoosterPackOpenStatus Body(ActionResult<BoosterPackOpenStatus> res) => (BoosterPackOpenStatus)((ObjectResult)res.Result).Value;

        private async Task<BoosterPackOpenStatus> StatusOf(string key, ulong shindenId = ShindenId)
            => (await Controller().GetShindenUserPacksOpenStatusAsync(shindenId, key)).Value;

        private int CardCount(ulong discordId)
        {
            using var db = Open();
            return db.Cards.AsQueryable().Count(x => x.GameDeckId == discordId);
        }

        private void SetMaxCards(ulong discordId, Func<int, long> max)
        {
            using var db = Open();
            var deck = db.GameDecks.AsQueryable().Single(x => x.Id == discordId);
            deck.MaxNumberOfCards = max(db.Cards.AsQueryable().Count(x => x.GameDeckId == discordId));
            db.SaveChanges();
        }

        [Fact]
        public async Task Open_Returns202_ThenDoneWithCards()
        {
            var key = NewKey();
            var res = await SendOpen(key, count: 2);

            Assert.Equal(202, res.StatusOf());
            Assert.Equal(BoosterPackOpenStatus.Pending, Body(res).Status);
            Assert.Equal(BoosterPackOpenStatus.Pending, (await StatusOf(key)).Status);
            Assert.Equal(0, CardCount(DiscordId));

            await RunQueuedAsync();

            var done = await StatusOf(key);
            Assert.Equal(BoosterPackOpenStatus.Done, done.Status);
            Assert.Equal(2, done.CardIds.Count);
            Assert.Equal(done.CardIds, _queuedImages);
            Assert.Equal(done.CardIds, done.Cards.Select(x => x.Id));
            Assert.All(done.Cards, x => Assert.Equal(DiscordId, x.GameDeckId));
            Assert.Equal(2, CardCount(DiscordId));

            using var db = Open();
            Assert.Equal(1, db.UsersStats.AsQueryable().Single(x => x.UserId == DiscordId).OpenedBoosterPacks);
        }

        [Fact]
        public async Task Open_Replay_DoesNotDrawAgain()
        {
            var key = NewKey();
            await SendOpen(key);
            await RunQueuedAsync();

            var controller = Controller();
            var res = await SendOpen(key, controller: controller);

            Assert.Equal(200, res.StatusOf());
            Assert.Equal(BoosterPackOpenStatus.Done, Body(res).Status);
            Assert.Single(Body(res).Cards);
            Assert.True(Replayed(controller));
            Assert.Equal(1, _drawCalls);
            Assert.Equal(1, CardCount(DiscordId));
            Assert.Empty(_executor.Added);
        }

        [Fact]
        public async Task Open_RetryWhilePending_ReturnsPending_WithoutSecondDraw()
        {
            var key = NewKey();
            await SendOpen(key);

            var controller = Controller();
            var res = await SendOpen(key, controller: controller);

            Assert.Equal(202, res.StatusOf());
            Assert.Equal(BoosterPackOpenStatus.Pending, Body(res).Status);
            Assert.True(Replayed(controller));
            Assert.Single(_background);

            await RunBackgroundAsync();
            Assert.Single(_executor.Added);
            Assert.Equal(BoosterPackOpenStatus.Pending, (await StatusOf(key)).Status);

            await RunQueuedAsync();
            Assert.Equal(1, CardCount(DiscordId));
            Assert.Equal(1, _drawCalls);
        }

        [Fact]
        public async Task Open_DrawsOutsideTheQueue_AndQueuesOnlyTheSave()
        {
            var key = NewKey();
            await SendOpen(key);

            Assert.Empty(_executor.Added);
            Assert.Equal(0, _drawCalls);

            await RunBackgroundAsync();

            Assert.Equal(1, _drawCalls);
            Assert.Single(_executor.Added);
            Assert.Equal(0, CardCount(DiscordId));
        }

        [Fact]
        public async Task Open_QueueFullAfterDraw_FailsWithError_AndKeyStaysFree()
        {
            var key = NewKey();
            await SendOpen(key);
            _executor.Accept = false;
            await RunBackgroundAsync();
            _executor.Accept = true;

            var failed = await StatusOf(key);
            Assert.Equal(BoosterPackOpenStatus.Failed, failed.Status);
            Assert.Equal(BoosterPackOpenStatus.Error, failed.Reason);
            Assert.Equal(0, CardCount(DiscordId));

            Assert.Equal(202, (await SendOpen(key)).StatusOf());
            await RunQueuedAsync();
            Assert.Equal(BoosterPackOpenStatus.Done, (await StatusOf(key)).Status);
        }

        [Fact]
        public async Task Open_IncompleteDraw_FailsWithoutSaving_AndKeyStaysFree()
        {
            var key = NewKey();
            _drawFails = true;
            await SendOpen(key);
            await RunBackgroundAsync();

            Assert.Empty(_executor.Added);
            var failed = await StatusOf(key);
            Assert.Equal(BoosterPackOpenStatus.Failed, failed.Status);
            Assert.Equal(BoosterPackOpenStatus.ShindenUnavailable, failed.Reason);
            Assert.Equal(0, CardCount(DiscordId));
            Assert.Equal(0, RecordCount());

            _drawFails = false;
            Assert.Equal(202, (await SendOpen(key)).StatusOf());
            Assert.Equal(BoosterPackOpenStatus.Pending, (await StatusOf(key)).Status);
            await RunQueuedAsync();
            Assert.Equal(BoosterPackOpenStatus.Done, (await StatusOf(key)).Status);
            Assert.Equal(1, CardCount(DiscordId));
        }

        [Fact]
        public async Task Open_NoSpace_Returns409WithCode()
        {
            SetMaxCards(DiscordId, cards => cards);

            var res = await SendOpen(NewKey());
            Assert.Equal(409, res.StatusOf());
            Assert.Equal(Sanakan.Api.Controllers.WaifuController.NoSpaceCode, ApiBody.Code(res.Result));
            Assert.Empty(_executor.Added);
        }

        [Fact]
        public async Task Open_SpaceGoneInBackground_FailsNoSpace_ThenPackFallbackWorksWithSameKey()
        {
            var key = NewKey();
            SetMaxCards(DiscordId, cards => cards + 1);
            await SendOpen(key);
            SetMaxCards(DiscordId, cards => cards);
            await RunQueuedAsync();

            var failed = await StatusOf(key);
            Assert.Equal(BoosterPackOpenStatus.Failed, failed.Status);
            Assert.Equal(BoosterPackOpenStatus.NoSpace, failed.Reason);
            Assert.Equal(0, CardCount(DiscordId));
            Assert.Empty(_queuedImages);

            _executor.RunImmediately = true;
            Assert.IsType<UserWithToken>((await Send(key, count: 1)).Value);
            Assert.Equal(1, PackCount(DiscordId));
        }

        private void AddCards(ulong discordId, int count)
        {
            using var db = Open();
            for (int i = 0; i < count; i++)
                db.Cards.Add(new Card { Character = 900, Name = "Owned", GameDeckId = discordId, Tags = new List<Tag>() });
            db.SaveChanges();
        }

        [Fact]
        public async Task Open_SpaceCheckInBackground_CountsCardsAlreadyOwned()
        {
            AddCards(DiscordId, 2);
            SetMaxCards(DiscordId, cards => cards + 1);
            var key = NewKey();
            await SendOpen(key);
            AddCards(DiscordId, 1);
            await RunQueuedAsync();

            Assert.Equal(BoosterPackOpenStatus.NoSpace, (await StatusOf(key)).Reason);
            Assert.Equal(3, CardCount(DiscordId));
        }

        [Fact]
        public async Task Open_KeepsOwnedCards_AndRemovesDrawnCharacterFromWishlist()
        {
            AddCards(DiscordId, 2);
            using (var db = Open())
            {
                db.Wishes.Add(new WishlistObject { GameDeckId = DiscordId, Type = WishlistObjectType.Character, ObjectId = 700, ObjectName = "Character", Entry = WishlistEntryType.Normal });
                db.SaveChanges();
            }

            var key = NewKey();
            await SendOpen(key);
            await RunQueuedAsync();

            Assert.Equal(BoosterPackOpenStatus.Done, (await StatusOf(key)).Status);
            Assert.Equal(3, CardCount(DiscordId));
            using var read = Open();
            Assert.False(read.Wishes.AsQueryable().Any(x => x.GameDeckId == DiscordId && x.ObjectId == 700));
        }

        [Fact]
        public async Task Open_LogsWishlistAndKcCardsInActivity_LikeTheBot()
        {
            using (var db = Open())
            {
                db.Wishes.Add(new WishlistObject { GameDeckId = DiscordId, Type = WishlistObjectType.Character, ObjectId = 700, ObjectName = "Character", Entry = WishlistEntryType.Normal });
                db.WishlistCountData.Add(new Sanakan.Database.Models.Analytics.WishlistCount { Id = 701, Count = 5, ACount = 5, Name = "x" });
                db.WishlistCountData.Add(new Sanakan.Database.Models.Analytics.WishlistCount { Id = 702, Count = 1, ACount = 1, Name = "y" });
                db.SaveChanges();
            }

            var key = NewKey();
            await SendOpen(key, count: 3);
            await RunQueuedAsync();

            var done = await StatusOf(key);
            Assert.Equal(BoosterPackOpenStatus.Done, done.Status);
            using var read = Open();
            var activities = read.UserActivities.AsQueryable().OrderBy(x => x.Type).ToList();
            Assert.Equal(new[] { (ActivityType.AcquiredCardKC, done.Cards.Single(x => x.Character == 701).Id),
                (ActivityType.AcquiredCardWishlist, done.Cards.Single(x => x.Character == 700).Id) }.OrderBy(x => x.Item1),
                activities.Select(x => (x.Type, x.TargetId)));
            Assert.All(activities, x => Assert.Equal(DiscordId, x.UserId));
            Assert.All(activities, x => Assert.Equal(ShindenId, x.ShindenId));
        }

        [Fact]
        public async Task Grant_KeepsPacksAlreadyOwned()
        {
            int Total()
            {
                using var db = Open();
                return db.BoosterPacks.AsQueryable().Count(x => x.GameDeckId == DiscordId);
            }

            _executor.RunImmediately = true;
            var before = Total();
            await Send(NewKey());
            await Send(NewKey());

            Assert.Equal(before + 2, Total());
        }

        [Fact]
        public async Task Open_FailedSave_FailsWithError_NothingSaved()
        {
            var key = NewKey();
            await SendOpen(key);
            _failSave = true;
            await RunQueuedAsync();
            _failSave = false;

            var failed = await StatusOf(key);
            Assert.Equal(BoosterPackOpenStatus.Failed, failed.Status);
            Assert.Equal(BoosterPackOpenStatus.Error, failed.Reason);
            Assert.Equal(0, CardCount(DiscordId));
            Assert.Equal(0, RecordCount());
            Assert.Empty(_queuedImages);
        }

        [Fact]
        public async Task Open_SameKeyOtherUserOrBody_Returns422()
        {
            var key = NewKey();
            await SendOpen(key);
            Assert.Equal(422, (await SendOpen(key, OtherShindenId)).StatusOf());

            await RunQueuedAsync();
            Assert.Equal(422, (await SendOpen(key, OtherShindenId)).StatusOf());
            Assert.Equal(422, (await SendOpen(key, count: 2)).StatusOf());
            Assert.Equal(0, CardCount(OtherDiscordId));
        }

        [Fact]
        public async Task OpenStatus_UnknownKeyOrOtherUser_Returns404()
        {
            var key = NewKey();
            Assert.Equal(404, (await Controller().GetShindenUserPacksOpenStatusAsync(ShindenId, key)).StatusOf());

            await SendOpen(key);
            Assert.Equal(404, (await Controller().GetShindenUserPacksOpenStatusAsync(OtherShindenId, key)).StatusOf());
            await RunQueuedAsync();
            Assert.Equal(404, (await Controller().GetShindenUserPacksOpenStatusAsync(OtherShindenId, key)).StatusOf());
        }

        [Fact]
        public async Task Open_UnknownUser_Returns404()
        {
            Assert.Equal(404, (await SendOpen(NewKey(), 99999)).StatusOf());
            Assert.Empty(_executor.Added);
        }

        [Fact]
        public async Task OpenWithoutKey_Returns400_AndDrawsNothing()
        {
            _executor.RunImmediately = true;

            Assert.Equal(400, (await SendOpen(null, count: 2)).StatusOf());
            await RunBackgroundAsync();
            Assert.Empty(_executor.Added);
            Assert.Equal(0, CardCount(DiscordId));
        }

        [Fact]
        public async Task DeleteExpired_RemovesOnlyOldRecords()
        {
            var now = _time.Now();
            using (var db = Open())
            {
                db.IdempotencyRecords.Add(new IdempotencyRecord { Scope = "test", Key = "old", RequestHash = "h", CreatedAt = now - Idempotency.Retention - TimeSpan.FromMinutes(1) });
                db.IdempotencyRecords.Add(new IdempotencyRecord { Scope = "test", Key = "fresh", RequestHash = "h", CreatedAt = now - TimeSpan.FromHours(47) });
                await db.SaveChangesAsync();
            }

            using (var db = Open())
                Assert.Equal(1, await Idempotency.DeleteExpiredAsync(db, now));

            using var read = Open();
            Assert.Equal("fresh", (await read.IdempotencyRecords.AsQueryable().SingleAsync()).Key);
        }
    }
}
