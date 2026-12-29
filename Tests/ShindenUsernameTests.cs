using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Config.Model;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Cache;
using Xunit;

namespace Artifacts
{
    public class ShindenUsernameTests : IDisposable
    {
        private const ulong LinkedDiscordId = 95001;
        private const ulong LinkedShindenId = 96001;
        private const ulong UnlinkedDiscordId = 95002;

        private readonly SqliteConnection _connection = new SqliteConnection("Data Source=:memory:");
        private readonly FixedTime _time = new FixedTime();
        private readonly LocalHttpServer _shindenServer;
        private int _running, _maxRunning, _requests;
        private readonly List<int> _batches = new();
        private volatile bool _shindenDown;

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly SqliteConnection _connection;
            public TestDatabase(SqliteConnection connection) : base(new FakeConfig()) => _connection = connection;
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection);
        }

        private sealed class TestController : UserController
        {
            private readonly Func<DatabaseContext> _factory;
            public TestController(FixedTime time, Sanakan.Services.Shinden shinden, Func<DatabaseContext> factory)
                : base(null, null, new ListLogger(), new FakeExecutor(), new FakeConfig(), time, shinden)
                => _factory = factory;
            protected override DatabaseContext CreateDatabaseContext() => _factory();
        }

        public ShindenUsernameTests()
        {
            _connection.Open();
            Sanakan.Database.SqliteText.RegisterPow(_connection);
            using (var db = Open())
            {
                db.Database.EnsureCreated();
                var linked = new User().Default(LinkedDiscordId, _time.Now());
                linked.Shinden = LinkedShindenId;
                db.Users.Add(linked);
                db.Users.Add(new User().Default(UnlinkedDiscordId, _time.Now()));
                db.SaveChanges();
            }

            _shindenServer = new LocalHttpServer(async ctx =>
            {
                Interlocked.Increment(ref _requests);
                var now = Interlocked.Increment(ref _running);
                lock (this) _maxRunning = Math.Max(_maxRunning, now);
                await Task.Delay(100);
                Interlocked.Decrement(ref _running);

                if (_shindenDown)
                {
                    ctx.Response.Abort();
                    return;
                }

                lock (_batches) _batches.Add(ctx.Request.QueryString["ids"].Split(',').Length);
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(OwnerNameLookupTests.UsersByIds(ctx)));
                ctx.Response.Close();
            });
        }

        public void Dispose()
        {
            _shindenServer.Dispose();
            _connection.Dispose();
        }

        private TestDatabase Open() => new TestDatabase(_connection);

        private Sanakan.Services.Shinden Shinden()
        {
            var client = Sanakan.ShindenCompat.ShindenClient.Create(new ConfigShinden { Token = "token", UserAgent = "tests",
                Marmolade = "marmolade", BaseUri = _shindenServer.BaseUrl }, null, null, TimeSpan.FromSeconds(5));
            return new Sanakan.Services.Shinden(client, null, null, new ListLogger(), _time);
        }

        private TestController Controller(Sanakan.Services.Shinden shinden = null)
            => ControllerHarness.Attach(new TestController(_time, shinden ?? Shinden(), Open));

        [Fact]
        public void ByDiscordId_NeedsAPlayer()
        {
            var method = typeof(UserController).GetMethod(nameof(UserController.GetShindenUsernameByDiscordId));
            var authorize = Assert.Single(method.GetCustomAttributes(typeof(AuthorizeAttribute), false));
            Assert.Equal("Player", ((AuthorizeAttribute)authorize).Policy);
        }

        [Fact]
        public async Task ByDiscordId_GivesTheSameNameAsTheShindenId()
        {
            var shinden = Shinden();
            var byDiscord = await Controller(shinden).GetShindenUsernameByDiscordId(LinkedDiscordId);
            var byShinden = await Controller(shinden).GetShindenUsernameByShindenId(LinkedShindenId);

            Assert.Equal($"gracz{LinkedShindenId}", byDiscord.Value);
            Assert.Equal(byShinden.Value, byDiscord.Value);
            Assert.Equal(1, _requests);
        }

        [Fact]
        public async Task ByDiscordId_UnknownPlayer_IsNotFound()
        {
            Assert.Equal(404, (await Controller().GetShindenUsernameByDiscordId(1)).StatusOf());
            Assert.Equal(0, _requests);
        }

        [Fact]
        public async Task ByDiscordId_PlayerWithoutShinden_IsNotFound_WithoutAskingShinden()
        {
            Assert.Equal(404, (await Controller().GetShindenUsernameByDiscordId(UnlinkedDiscordId)).StatusOf());
            Assert.Equal(0, _requests);
        }

        [Fact]
        public async Task ByDiscordId_ShindenDown_IsUnavailable()
        {
            _shindenDown = true;
            Assert.Equal(503, (await Controller().GetShindenUsernameByDiscordId(LinkedDiscordId)).StatusOf());
        }

        [Fact]
        public async Task ManyNewNames_AreFetchedAtMostFiveAtATime()
        {
            var shinden = Shinden();
            var names = await Task.WhenAll(Enumerable.Range(1, 20).Select(i => shinden.GetUserNameAsync(7000 + (ulong)i)));

            Assert.Equal(Enumerable.Range(1, 20).Select(i => $"gracz{7000 + i}"), names);
            Assert.Equal(20, _requests);
            Assert.InRange(_maxRunning, 2, Sanakan.Services.Shinden.UserNameFetches);
        }

        [Fact]
        public async Task ManyStaleNames_AreRefreshedAtMostFiveAtATime()
        {
            var shinden = Shinden();
            var ids = Enumerable.Range(1, 20).Select(i => 8000 + (ulong)i).ToList();
            await Task.WhenAll(ids.Select(shinden.GetUserNameAsync));
            _maxRunning = 0;
            _requests = 0;

            _time.Value = _time.Value.AddDays(2);
            var stale = await Task.WhenAll(ids.Select(shinden.GetUserNameAsync));
            Assert.All(stale, Assert.NotNull);

            for (int i = 0; i < 3000 && Volatile.Read(ref _requests) < ids.Count; i++)
                await Task.Delay(10);
            for (int i = 0; i < 3000 && Volatile.Read(ref _running) > 0; i++)
                await Task.Delay(10);

            Assert.Equal(ids.Count, _requests);
            Assert.InRange(_maxRunning, 1, Sanakan.Services.Shinden.UserNameFetches);
        }

        [Fact]
        public async Task ManyNames_AreAskedForAHundredAtATime()
        {
            var ids = Enumerable.Range(1, 250).Select(i => 9000 + (ulong)i).ToList();
            var names = await Shinden().GetUserNamesAsync(ids.Append(0ul));

            Assert.Equal(ids.Count, names.Count);
            Assert.All(ids, id => Assert.Equal($"gracz{id}", names[id]));
            Assert.Equal(new[] { 50, 100, 100 }, _batches.OrderBy(x => x));
        }

        [Fact]
        public async Task NameFetchedWhileWaitingForASlot_IsNotAskedForAgain()
        {
            var cache = new KeyedCache<ulong, string>(TimeSpan.FromHours(24), TimeSpan.FromMinutes(5), TimeSpan.FromDays(30), maxFetches: 1);
            var release = new TaskCompletionSource<IReadOnlyDictionary<ulong, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fetches = 0;
            Task<IReadOnlyDictionary<ulong, string>> Fetch(IReadOnlyList<ulong> keys) { Interlocked.Increment(ref fetches); return release.Task; }
            var now = new DateTime(2026, 1, 1);

            var first = cache.GetManyStaleAndRefreshAsync(new ulong[] { 5 }, Fetch, 100, now);
            var second = cache.GetManyStaleAndRefreshAsync(new ulong[] { 5 }, Fetch, 100, now);
            release.SetResult(new Dictionary<ulong, string> { [5] = "nick" });

            Assert.Equal("nick", (await first)[5]);
            Assert.Equal("nick", (await second)[5]);
            Assert.Equal(1, fetches);
        }
    }
}
