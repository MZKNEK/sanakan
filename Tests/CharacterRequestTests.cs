using System;
using System.Collections.Generic;
using System.Linq;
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
using Sanakan.Services.PocketWaifu;
using Sanakan.ShindenCompat;
using Sanakan.ShindenCompat.Models;
using Xunit;
using Requests = Sanakan.Services.PocketWaifu.CharacterRequests;

namespace Artifacts
{
    public class CharacterRequestTests : IDisposable
    {
        private const ulong Player = 10, Other = 20, Admin = 77, Shinden = 54861, Missing = 99999;
        private const ulong ExistingCustom = CustomCharacters.IdStart + 5;
        private const string Link = "https://example.com/mira";

        private readonly SqliteConnection _connection = new SqliteConnection("Data Source=:memory:");
        private readonly FixedTime _time = new FixedTime();
        private readonly FakeExecutor _executor = new FakeExecutor { RunImmediately = true };
        private readonly Waifu _waifu;
        private bool _shindenDown;

        private sealed class TestDatabase : DatabaseContext
        {
            private readonly SqliteConnection _connection;
            public TestDatabase(SqliteConnection connection) : base(new FakeConfig()) => _connection = connection;
            protected override void OnConfiguring(DbContextOptionsBuilder builder) => builder.UseSqlite(_connection);
        }

        private sealed class TestController : CharacterRequestController
        {
            private readonly CharacterRequestTests _test;
            public List<CharacterRequest> Notified { get; } = new List<CharacterRequest>();

            public TestController(CharacterRequestTests test)
                : base(new FakeConfig(), test._time, test._executor, test._waifu) => _test = test;

            protected override DatabaseContext CreateDatabaseContext() => _test.Open();
            protected override Task<(ICharacterInfo Info, bool NotFound)> LookupAsync(ulong characterId) => _test.LookupAsync(characterId);
            protected override Task NotifyAsync(CharacterRequest request, Card card)
            {
                Notified.Add(request);
                return Task.CompletedTask;
            }
        }

        public CharacterRequestTests()
        {
            _waifu = new Waifu(null, null, null, new ListLogger(), null, null, null, _time, null, null, new FakeConfig());
            _connection.Open();
            SqliteText.RegisterPow(_connection);
            using var db = Open();
            db.Database.EnsureCreated();

            var player = new User().Default(Player, _time.Now());
            player.GameDeck.Items.Add(Requests.Wand.ToItem(2));
            player.GameDeck.Cards.Add(new Card { Character = ExistingCustom, Name = "Mira Kowalska", Title = "Sanakan", Unique = true, Tags = new List<Tag>() });
            db.Users.Add(player);
            db.Users.Add(new User().Default(Other, _time.Now()));
            db.SaveChanges();
        }

        public void Dispose() => _connection.Dispose();

        private DatabaseContext Open() => new TestDatabase(_connection);

        private Task<(ICharacterInfo Info, bool NotFound)> LookupAsync(ulong characterId)
        {
            if (_shindenDown)
                return Task.FromResult<(ICharacterInfo, bool)>((null, false));
            if (characterId != Shinden)
                return Task.FromResult<(ICharacterInfo, bool)>((null, true));

            ICharacterInfo info = new Sanakan.ShindenCompat.Models.Entities.CharacterInfo { Id = Shinden, FirstName = "Gintoki", LastName = "Sakata" };
            return Task.FromResult((info, false));
        }

        private async Task<Requests.Result> CreateAsync(ulong userId, ulong characterId, string name = null, string title = null, string link = null)
        {
            using var db = Open();
            return await Requests.CreateAsync(db, _waifu, _time.Now(), LookupAsync, userId, characterId, name, title, link);
        }

        private Task<Requests.Result> CreateNewAsync(string name = "Ala Nowak", string title = "Opowieść", string link = Link)
            => CreateAsync(Player, 0, name, title, link);

        private long Wands(ulong userId)
        {
            using var db = Open();
            return db.Items.AsNoTracking().Where(x => x.GameDeckId == userId && x.Type == Requests.Wand).Sum(x => (long?)x.Count) ?? 0;
        }

        private List<Card> Cards(ulong userId)
        {
            using var db = Open();
            return db.Cards.AsNoTracking().Where(x => x.GameDeckId == userId).ToList();
        }

        [Fact]
        public async Task ShindenCharacter_GetsTheCardAtOnce()
        {
            var result = await CreateAsync(Player, Shinden);

            Assert.True(result.Ok);
            Assert.Equal(CharacterRequestStatus.Accepted, result.Request.Status);
            Assert.Equal(1, Wands(Player));

            var card = Assert.Single(Cards(Player), x => x.Character == Shinden);
            Assert.Equal(card.Id, result.Request.CardId);
            Assert.Equal(Shinden, result.Request.CardCharacterId);
            Assert.Equal(Player, card.FirstIdOwner);
            Assert.Equal(CardSource.GodIntervention, card.Source);
            Assert.Equal("Gintoki Sakata", result.Request.Name);
            Assert.Equal(Player, result.Request.ClosedBy);
        }

        [Fact]
        public async Task ShindenCharacter_MissingOrShindenDown_KeepsTheWand()
        {
            Assert.Equal(Requests.RequestError.CharacterNotFound, (await CreateAsync(Player, Missing)).Error);

            _shindenDown = true;
            Assert.Equal(Requests.RequestError.ShindenUnavailable, (await CreateAsync(Player, Shinden)).Error);

            Assert.Equal(2, Wands(Player));
            using var db = Open();
            Assert.False(await db.CharacterRequests.AnyAsync());
        }

        [Fact]
        public async Task WithoutWandOrProfile_NothingHappens()
        {
            Assert.Equal(Requests.RequestError.NoWand, (await CreateAsync(Other, Shinden)).Error);
            Assert.Equal(Requests.RequestError.NoProfile, (await CreateAsync(12345, Shinden)).Error);
            Assert.Empty(Cards(Other));
        }

        [Fact]
        public async Task ShindenCharacter_NeedsRoomInTheDeck_MadeUpOnesDoNot()
        {
            using (var db = Open())
            {
                (await db.GameDecks.SingleAsync(x => x.Id == Player)).MaxNumberOfCards = 1;
                await db.SaveChangesAsync();
            }

            Assert.Equal(Requests.RequestError.NoRoom, (await CreateAsync(Player, Shinden)).Error);
            Assert.Equal(2, Wands(Player));

            var request = (await CreateNewAsync()).Request;
            using (var db = Open())
                Assert.True((await Requests.AcceptAsync(db, _waifu, _time.Now(), request.Id, Admin)).Ok);
        }

        [Theory]
        [InlineData("", "Tytuł", Link, Requests.RequestError.BadName)]
        [InlineData("Ala", " ", Link, Requests.RequestError.BadTitle)]
        [InlineData("Ala", "Tytuł", "example.com/ala", Requests.RequestError.BadLink)]
        [InlineData("Ala", "Tytuł", "javascript:alert(1)", Requests.RequestError.BadLink)]
        [InlineData("Ala", "Tytuł", null, Requests.RequestError.BadLink)]
        public async Task NewCharacter_NeedsNameTitleAndLink(string name, string title, string link, Requests.RequestError error)
        {
            Assert.Equal(error, (await CreateNewAsync(name, title, link)).Error);
            Assert.Equal(2, Wands(Player));
        }

        [Fact]
        public async Task NewCharacter_WaitsAndTakesTheWand()
        {
            var result = await CreateNewAsync();

            Assert.True(result.Ok);
            Assert.Null(result.Card);
            Assert.Equal(CharacterRequestStatus.Pending, result.Request.Status);
            Assert.Equal((0ul, "Ala Nowak", "Opowieść", Link), (result.Request.CharacterId, result.Request.Name, result.Request.Title, result.Request.Link));
            Assert.Equal(1, Wands(Player));
            Assert.Single(Cards(Player));
        }

        [Fact]
        public async Task ExistingCustomCharacter_WaitsWithItsNameAndTitle()
        {
            var result = await CreateAsync(Player, ExistingCustom);

            Assert.Equal(CharacterRequestStatus.Pending, result.Request.Status);
            Assert.Equal(("Mira Kowalska", "Sanakan"), (result.Request.Name, result.Request.Title));
            Assert.Equal(Requests.RequestError.CharacterNotFound, (await CreateAsync(Player, ExistingCustom + 1)).Error);
        }

        [Fact]
        public async Task Accept_GivesNewCustomCharactersTheNextIds()
        {
            var first = (await CreateNewAsync()).Request;
            var second = (await CreateNewAsync("Ola Nowak")).Request;

            Requests.Result accepted;
            using (var db = Open())
                accepted = await Requests.AcceptAsync(db, _waifu, _time.Now(), first.Id, Admin);
            using (var db = Open())
                await Requests.AcceptAsync(db, _waifu, _time.Now(), second.Id, Admin);

            Assert.True(accepted.Ok);
            Assert.Equal(ExistingCustom + 1, accepted.Card.Character);
            Assert.True(accepted.Card.Unique);
            Assert.Equal(("Ala Nowak", "Opowieść"), (accepted.Card.Name, accepted.Card.Title));
            Assert.Equal((CharacterRequestStatus.Accepted, Admin, accepted.Card.Id), (accepted.Request.Status, accepted.Request.ClosedBy, accepted.Request.CardId));
            Assert.Contains(Cards(Player), x => x.Character == ExistingCustom + 2 && x.Name == "Ola Nowak");

            using (var db = Open())
            {
                Assert.Equal(Requests.RequestError.NotPending, (await Requests.AcceptAsync(db, _waifu, _time.Now(), first.Id, Admin)).Error);
                Assert.Equal(Requests.RequestError.NotPending, (await Requests.RejectAsync(db, _time.Now(), first.Id, Admin, null)).Error);
            }
            Assert.Equal(3, Cards(Player).Count);
            Assert.Equal(0, Wands(Player));
        }

        [Fact]
        public async Task Accept_CanJoinAnExistingCustomCharacter()
        {
            var request = (await CreateNewAsync("Mira K.")).Request;

            using var db = Open();
            Assert.Equal(Requests.RequestError.BadCharacter, (await Requests.AcceptAsync(db, _waifu, _time.Now(), request.Id, Admin, Shinden)).Error);
            Assert.Equal(Requests.RequestError.CharacterNotFound, (await Requests.AcceptAsync(db, _waifu, _time.Now(), request.Id, Admin, ExistingCustom + 9)).Error);

            var accepted = await Requests.AcceptAsync(db, _waifu, _time.Now(), request.Id, Admin, ExistingCustom);
            Assert.Equal((ExistingCustom, "Mira Kowalska"), (accepted.Card.Character, accepted.Card.Name));
        }

        [Fact]
        public async Task Reject_GivesTheSameWandBack()
        {
            using (var db = Open())
            {
                var deck = await db.GameDecks.Include(x => x.Items).SingleAsync(x => x.Id == Other);
                deck.Items.Add(Requests.Wand.ToItem(1, Quality.Gamma, true));
                await db.SaveChangesAsync();
            }

            var request = (await CreateAsync(Other, 0, "Ala", "Tytuł", Link)).Request;
            Assert.Equal(Quality.Gamma, request.WandQuality);
            Assert.Equal(0, Wands(Other));

            Requests.Result rejected;
            using (var db = Open())
                rejected = await Requests.RejectAsync(db, _time.Now(), request.Id, Admin, "  brak informacji  ");

            Assert.Equal((CharacterRequestStatus.Rejected, "brak informacji", Admin), (rejected.Request.Status, rejected.Request.Reason, rejected.Request.ClosedBy));
            using (var db = Open())
            {
                var wand = await db.Items.SingleAsync(x => x.GameDeckId == Other && x.Type == Requests.Wand);
                Assert.Equal((1L, Quality.Gamma), (wand.Count, wand.Quality));
                Assert.Equal(Requests.RequestError.NotPending, (await Requests.RejectAsync(db, _time.Now(), request.Id, Admin, null)).Error);
            }
            Assert.Equal(1, Wands(Other));
        }

        [Fact]
        public async Task Cancel_OnlyByTheOwner_GivesTheWandBack()
        {
            var request = (await CreateNewAsync()).Request;

            using var db = Open();
            Assert.Equal(Requests.RequestError.NotYours, (await Requests.CancelAsync(db, _time.Now(), request.Id, Other)).Error);
            Assert.Equal(Requests.RequestError.NotFound, (await Requests.CancelAsync(db, _time.Now(), request.Id + 100, Player)).Error);

            var cancelled = await Requests.CancelAsync(db, _time.Now(), request.Id, Player);
            Assert.Equal(CharacterRequestStatus.Cancelled, cancelled.Request.Status);
            Assert.Equal(2, Wands(Player));
        }

        [Fact]
        public async Task Lists_PendingOldestFirst_PlayersNewestFirst()
        {
            using (var setup = Open())
            {
                (await setup.Items.SingleAsync(x => x.GameDeckId == Player && x.Type == Requests.Wand)).Count = 3;
                await setup.SaveChangesAsync();
            }

            var first = (await CreateNewAsync()).Request;
            await CreateAsync(Player, Shinden);
            var third = (await CreateAsync(Player, ExistingCustom)).Request;

            using var db = Open();
            Assert.Equal(new[] { first.Id, third.Id }, (await Requests.ListPendingAsync(db)).Select(x => x.Id));
            Assert.Equal(3, (await Requests.ListAsync(db, Player, null)).Count);
            Assert.Equal(third.Id, (await Requests.ListAsync(db, Player, null)).First().Id);
            Assert.Empty(await Requests.ListAsync(db, Other, null));
            Assert.Single(await Requests.ListAsync(db, null, CharacterRequestStatus.Accepted));
        }

        [Fact]
        public void Controller_IsOnlyForTheSansiteKey()
        {
            var policies = typeof(CharacterRequestController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Select(x => x.Policy);
            Assert.Equal(new[] { "Sansite" }, policies);

            var actions = typeof(CharacterRequestController).GetMethods().Where(x => x.DeclaringType == typeof(CharacterRequestController));
            Assert.All(actions, x => Assert.Empty(x.GetCustomAttributes(typeof(AuthorizeAttribute), true)));
            Assert.All(actions, x => Assert.Empty(x.GetCustomAttributes(typeof(AllowAnonymousAttribute), true)));
        }

        [Fact]
        public async Task Api_CreatesListsAcceptsAndRejects()
        {
            var controller = ControllerHarness.Attach(new TestController(this));

            var immediate = Assert.IsType<CharacterRequestView>(Assert.IsType<OkObjectResult>(
                await controller.CreateForDiscordAsync(Player, new CharacterRequestCreate { CharacterId = Shinden })).Value);
            Assert.Equal(CharacterRequestStatus.Accepted, immediate.Status);
            Assert.NotEqual(0ul, immediate.CardId);
            Assert.Empty(controller.Notified);
            Assert.Equal(404, (await controller.CreateForDiscordAsync(Player, new CharacterRequestCreate { CharacterId = Missing })).StatusOf());

            var pending = Assert.IsType<CharacterRequestView>(Assert.IsType<OkObjectResult>(
                await controller.CreateForDiscordAsync(Player, new CharacterRequestCreate { Name = "Ala", Title = "Tytuł", Link = Link })).Value);
            Assert.Equal(CharacterRequestStatus.Pending, pending.Status);
            Assert.Equal(Player.ToString(), pending.UserId);

            var listed = Assert.IsType<List<CharacterRequestView>>(Assert.IsType<OkObjectResult>(await controller.ListAsync(CharacterRequestStatus.Pending)).Value);
            Assert.Equal(pending.Id, Assert.Single(listed).Id);

            Assert.Equal(400, (await controller.CreateForDiscordAsync(Player, new CharacterRequestCreate { Name = "Ala", Title = "Tytuł", Link = "nie link" })).StatusOf());
            Assert.Equal(409, (await controller.CreateForDiscordAsync(Other, new CharacterRequestCreate { CharacterId = Shinden })).StatusOf());

            var accepted = Assert.IsType<CharacterRequestView>(Assert.IsType<OkObjectResult>(
                await controller.AcceptAsync(pending.Id, new CharacterRequestAccept { By = Admin })).Value);
            Assert.Equal((CharacterRequestStatus.Accepted, Admin.ToString()), (accepted.Status, accepted.ClosedBy));
            Assert.True(CustomCharacters.IsCustom(accepted.CardCharacterId));
            Assert.Equal(pending.Id, Assert.Single(controller.Notified).Id);

            Assert.Equal(409, (await controller.RejectAsync(pending.Id)).StatusOf());
            Assert.Equal(404, (await controller.RejectAsync(pending.Id + 100)).StatusOf());
            Assert.Equal(404, (await controller.GetAsync(pending.Id + 100)).StatusOf());
        }

        [Fact]
        public async Task Api_RejectGivesTheWandBackAndTellsThePlayer()
        {
            var controller = ControllerHarness.Attach(new TestController(this));
            var pending = Assert.IsType<CharacterRequestView>(Assert.IsType<OkObjectResult>(
                await controller.CreateForDiscordAsync(Player, new CharacterRequestCreate { CharacterId = ExistingCustom })).Value);
            Assert.Equal(1, Wands(Player));

            var rejected = Assert.IsType<CharacterRequestView>(Assert.IsType<OkObjectResult>(
                await controller.RejectAsync(pending.Id, new CharacterRequestReject { Reason = "duplikat" })).Value);

            Assert.Equal((CharacterRequestStatus.Rejected, "duplikat", "0"), (rejected.Status, rejected.Reason, rejected.ClosedBy));
            Assert.Equal(2, Wands(Player));
            Assert.Single(controller.Notified);
            // the queue of the player who made the request runs the decision
            Assert.All(_executor.Added, x => Assert.Equal(new[] { Player }, x.GetOwners()));
        }

        [Fact]
        public async Task Api_FullQueue_ChangesNothing()
        {
            _executor.Accept = false;
            var controller = ControllerHarness.Attach(new TestController(this));

            Assert.Equal(503, (await controller.CreateForDiscordAsync(Player, new CharacterRequestCreate { CharacterId = Shinden })).StatusOf());
            Assert.Equal(2, Wands(Player));
        }
    }
}
