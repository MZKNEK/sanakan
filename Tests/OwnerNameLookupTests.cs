using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sanakan;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Config.Model;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Cache;
using Xunit;

namespace Artifacts
{
    // a card list page can have dozens of owners: their Shinden names are looked up a few at a time, stale ones are served at once
    [Collection(nameof(CachedCardListTests))]
    public class OwnerNameLookupTests : IDisposable
    {
        private const int Owners = 12;

        private readonly string _path = Path.Combine(Path.GetTempPath(), $"sanakan-ownernames-{Guid.NewGuid():N}.db");
        private readonly FakeConfig _config = new FakeConfig();
        private readonly FixedTime _time = new FixedTime();
        private readonly LocalHttpServer _shindenServer;
        private int _requests;

        public OwnerNameLookupTests()
        {
            _config.Model.DatabaseProvider = DatabaseProvider.Sqlite;
            _config.Model.ConnectionString = $"Data Source={_path}";
            QueryCache.ExpireTag(CacheTags.UltimateCards);
            using (var db = new DatabaseContext(_config))
            {
                db.EnsureReady();
                for (ulong i = 1; i <= Owners; i++)
                {
                    var user = new User().Default(100 + i, _time.Now());
                    user.Shinden = 2000 + i;
                    user.GameDeck.Cards.Add(new Card { Id = i, Character = i, Name = $"karta {i}", Rarity = Rarity.A, FromFigure = true, Tags = new List<Tag>(), CreationDate = new DateTime(2026, 1, 1) });
                    db.Users.Add(user);
                }
                db.SaveChanges();
            }

            _shindenServer = new LocalHttpServer(async ctx =>
            {
                Interlocked.Increment(ref _requests);
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(UsersByIds(ctx)));
                ctx.Response.Close();
            });
        }

        // answers v1/users/by-ids like Shinden: every asked id is an account named gracz{id}
        internal static string UsersByIds(System.Net.HttpListenerContext ctx)
        {
            Assert.Equal("/v1/users/by-ids", ctx.Request.Url.AbsolutePath);
            var ids = ctx.Request.QueryString["ids"].Split(',');
            return "{ \"items\": [" + string.Join(",", ids.Select(id => $@"{{ ""id"": {id}, ""name"": ""gracz{id}"", ""avatar"": null }}")) + "] }";
        }

        public void Dispose()
        {
            _shindenServer.Dispose();
            QueryCache.ExpireTag(CacheTags.UltimateCards);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch (IOException) { }
        }

        private WaifuController Controller()
        {
            var client = Sanakan.ShindenCompat.ShindenClient.Create(new ConfigShinden { Token = "token", UserAgent = "tests",
                Marmolade = "marmolade", BaseUri = _shindenServer.BaseUrl }, null, null, TimeSpan.FromSeconds(5));
            var shinden = new Sanakan.Services.Shinden(client, null, null, new ListLogger(), _time);
            return ControllerHarness.Attach(new WaifuController(client, null, new FakeExecutor(), null, _config, _time, shinden, null, null, null));
        }

        [Fact]
        public async Task CardList_AsksForAllOwnersInOneRequest()
        {
            var page = (await Controller().GetUltimateCardsWithOffsetAndFilterAsync(0, 50, new CardsQueryFilter { OrderBy = OrderType.IdDes })).Value;

            Assert.Equal(Owners, page.Cards.Count());
            Assert.All(page.Cards, x => Assert.Equal($"gracz{2000 + x.Id}", x.Username));
            Assert.Equal(1, _requests);
        }

        private static Func<IReadOnlyList<ulong>, Task<IReadOnlyDictionary<ulong, string>>> Values(string value)
            => keys => Task.FromResult<IReadOnlyDictionary<ulong, string>>(keys.ToDictionary(x => x, _ => value));

        [Fact]
        public async Task StaleName_IsServedAtOnce_AndRefreshedOnceInTheBackground()
        {
            var cache = new KeyedCache<ulong, string>(TimeSpan.FromHours(24), TimeSpan.FromMinutes(5), TimeSpan.FromDays(30));
            var now = new DateTime(2026, 1, 1);
            await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1 }, Values("stara"), 100, now);
            var release = new TaskCompletionSource<IReadOnlyDictionary<ulong, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fetches = 0;
            Task<IReadOnlyDictionary<ulong, string>> Fetch(IReadOnlyList<ulong> keys) { Interlocked.Increment(ref fetches); return release.Task; }

            var later = now.AddDays(2);
            Assert.Equal("stara", (await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1 }, Fetch, 100, later))[1]);
            Assert.Equal("stara", (await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1 }, Fetch, 100, later))[1]);
            release.SetResult(new Dictionary<ulong, string> { [1] = "nowa" });
            // the refresh runs on the thread pool, which a busy CI runner can delay
            for (int i = 0; i < 3000 && cache.Peek(1) != "nowa"; i++)
                await Task.Delay(10);

            Assert.Equal(1, fetches);
            Assert.Equal("nowa", (await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1 }, Fetch, 100, later))[1]);
        }

        [Fact]
        public async Task UnknownName_WaitsForTheLookup()
        {
            var cache = new KeyedCache<ulong, string>(TimeSpan.FromHours(24), TimeSpan.FromMinutes(5), TimeSpan.FromDays(30));

            Assert.Equal("nowy", (await cache.GetManyStaleAndRefreshAsync(new ulong[] { 7 }, Values("nowy"), 100, new DateTime(2026, 1, 1)))[7]);
        }

        [Fact]
        public async Task Names_AreAskedForInBatches_KnownOnesAtOnce()
        {
            var cache = new KeyedCache<ulong, string>(TimeSpan.FromHours(24), TimeSpan.FromMinutes(5), TimeSpan.FromDays(30));
            var now = new DateTime(2026, 1, 1);
            await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1, 2 }, Values("znany"), 100, now);
            var batches = new List<int>();
            Task<IReadOnlyDictionary<ulong, string>> Fetch(IReadOnlyList<ulong> keys)
            {
                lock (batches) batches.Add(keys.Count);
                // an account that does not exist is left out
                return Task.FromResult<IReadOnlyDictionary<ulong, string>>(keys.Where(x => x != 250).ToDictionary(x => x, x => $"n{x}"));
            }

            var names = await cache.GetManyStaleAndRefreshAsync(Enumerable.Range(1, 250).Select(x => (ulong)x).Append(3ul), Fetch, 100, now.AddHours(1));

            Assert.Equal(new[] { 100, 100, 48 }, batches);
            Assert.Equal(249, names.Count);
            Assert.Equal("znany", names[1]);
            Assert.Equal("n3", names[3]);
            Assert.False(names.ContainsKey(250));
        }

        [Fact]
        public async Task NeverSeenName_ShindenDown_Throws_KnownOneIsKept()
        {
            var cache = new KeyedCache<ulong, string>(TimeSpan.FromHours(24), TimeSpan.FromMinutes(5), TimeSpan.FromDays(30));
            var now = new DateTime(2026, 1, 1);
            await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1 }, Values("stara"), 100, now);
            Task<IReadOnlyDictionary<ulong, string>> Down(IReadOnlyList<ulong> keys) => throw new Exception("down");

            Assert.Equal("stara", (await cache.GetManyStaleAndRefreshAsync(new ulong[] { 1 }, Down, 100, now.AddDays(2)))[1]);
            await Assert.ThrowsAsync<Exception>(() => cache.GetManyStaleAndRefreshAsync(new ulong[] { 1, 2 }, Down, 100, now.AddDays(2)));
            Assert.Equal("stara", cache.Peek(1));
        }
    }
}
