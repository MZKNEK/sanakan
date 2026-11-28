using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Xunit;

namespace Artifacts
{
    public class AccountTransferApiTests : IDisposable
    {
        private const ulong Old = 10, New = 20, Admin = 77;
        private readonly SqliteConnection _connection = new SqliteConnection("Data Source=:memory:");
        private readonly FakeExecutor _executor = new FakeExecutor { RunImmediately = true };
        private readonly FixedTime _time = new FixedTime();

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly SqliteConnection _connection;
            public TestDatabase(SqliteConnection connection) : base(new FakeConfig()) => _connection = connection;
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection);
        }

        private sealed class TestController : AccountTransferController
        {
            private readonly Func<DatabaseContext> _factory;
            public TestController(FakeExecutor executor, FixedTime time, Func<DatabaseContext> factory)
                : base(executor, new FakeConfig(), time, new ListLogger()) => _factory = factory;
            protected override DatabaseContext CreateDatabaseContext() => _factory();
        }

        public AccountTransferApiTests()
        {
            _connection.Open();
            Sanakan.Database.SqliteText.RegisterPow(_connection);
            using var db = Open();
            db.Database.EnsureCreated();
            db.Users.Add(new User().Default(1, _time.Now()));
            var old = new User().Default(Old, _time.Now());
            old.TcCnt = 1234;
            old.GameDeck.Cards.Add(new Card { Id = 1000, Character = 7, Name = "a" });
            db.Users.Add(old);
            var target = new User().Default(New, _time.Now());
            target.GameDeck.Cards.Add(new Card { Id = 2000, Character = 8, Name = "b" });
            db.Users.Add(target);
            db.SaveChanges();
        }

        public void Dispose() => _connection.Dispose();
        private TestDatabase Open() => new TestDatabase(_connection);
        private TestController Controller() => ControllerHarness.Attach(new TestController(_executor, _time, Open));

        private static int? StatusOf(IActionResult result) => (result as ObjectResult)?.StatusCode;
        private static AccountTransferResult ValueOf(IActionResult result) => Assert.IsType<AccountTransferResult>(Assert.IsType<OkObjectResult>(result).Value);

        private Task<IActionResult> Move(ulong from = Old, ulong to = New)
            => Controller().MoveAsync(new AccountTransferController.MoveRequest { From = from, To = to, RequestedBy = Admin });

        [Fact]
        public async Task Move_ListAndUndo_WorkThroughTheApi()
        {
            var moved = ValueOf(await Move());
            Assert.Equal(1, moved.MovedCards);
            Assert.Equal(1, moved.ReplacedCards);
            Assert.Equal((Old, New, Admin), (moved.Transfer.From, moved.Transfer.To, moved.Transfer.RequestedBy));
            Assert.True(moved.Transfer.CanUndo);
            Assert.True(moved.Transfer.KeptTargetData);
            Assert.Equal(_time.Now() + Sanakan.Services.AccountMove.UndoPeriod, moved.Transfer.UndoUntil);

            using (var db = Open())
            {
                Assert.Equal(1234, (await db.Users.SingleAsync(x => x.Id == New)).TcCnt);
                Assert.False(await db.Users.AnyAsync(x => x.Id == Old));
            }

            var listed = Assert.Single((await Controller().ListAsync()).Value);
            Assert.Equal(moved.Transfer.Id, listed.Id);
            Assert.True(listed.CanUndo);

            // the repeated request finds no old account
            Assert.Equal(404, StatusOf(await Move()));

            var undone = ValueOf(await Controller().UndoAsync(moved.Transfer.Id));
            Assert.Equal(1, undone.MovedCards);
            Assert.False(undone.Transfer.CanUndo);
            Assert.False(undone.Transfer.KeptTargetData);
            Assert.Equal(_time.Now(), undone.Transfer.RevertedAt);

            using (var db = Open())
            {
                Assert.Equal(1234, (await db.Users.SingleAsync(x => x.Id == Old)).TcCnt);
                Assert.Equal(New, (await db.Cards.SingleAsync(x => x.Id == 2000)).GameDeckId);
            }

            Assert.Equal(409, StatusOf(await Controller().UndoAsync(moved.Transfer.Id)));
        }

        [Fact]
        public async Task WrongRequests_GetClientErrors()
        {
            Assert.Equal(400, StatusOf(await Move(Old, Old)));
            Assert.Equal(400, StatusOf(await Move(Old, 1)));
            Assert.Equal(404, StatusOf(await Move(99, New)));
            Assert.Equal(404, StatusOf(await Controller().UndoAsync(5)));

            using var db = Open();
            Assert.Empty(await db.AccountTransfers.ToListAsync());
        }

        [Fact]
        public async Task Undo_AfterTheUndoPeriod_IsAConflict()
        {
            var moved = ValueOf(await Move());
            _time.Value += Sanakan.Services.AccountMove.UndoPeriod + TimeSpan.FromMinutes(1);

            Assert.False(Assert.Single((await Controller().ListAsync()).Value).CanUndo);
            Assert.Equal(409, StatusOf(await Controller().UndoAsync(moved.Transfer.Id)));
        }

        [Fact]
        public async Task FullQueue_IsReportedAndNothingMoves()
        {
            _executor.Accept = false;

            Assert.Equal(503, StatusOf(await Move()));
            using var db = Open();
            Assert.True(await db.Users.AnyAsync(x => x.Id == Old));
        }

        [Fact]
        public async Task Routes_NeedTheSiteTokenAndTakeIdsAsText()
        {
            using var api = new ApiServer();
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await api.Client.GetAsync("/api/accounttransfer")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await api.Client.PostAsync("/api/accounttransfer/5/undo", null)).StatusCode);

            var client = await api.AsSiteAsync();
            api.Executor.Accept = false;
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable,
                (await client.PostAsync("/api/accounttransfer", ApiServer.Json("{\"from\":\"10\",\"to\":20}"))).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest,
                (await client.PostAsync("/api/accounttransfer", ApiServer.Json("{\"from\":\"10\"}"))).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await client.PostAsync("/api/accounttransfer/5/undo", null)).StatusCode);
        }

        [Fact]
        public void AllRoutes_NeedTheSitePolicy()
        {
            var actions = typeof(AccountTransferController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.Equal(3, actions.Length);
            Assert.All(actions, x => Assert.Equal("Site", x.GetCustomAttribute<AuthorizeAttribute>()?.Policy));
        }
    }
}
