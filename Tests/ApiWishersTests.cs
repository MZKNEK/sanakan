using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Xunit;

namespace Artifacts
{
    // the API lists the same players as the kc and kca commands
    public class ApiWishersTests : IDisposable
    {
        private const ulong Character = 51;
        private const ulong OtherCharacter = 52;
        private const ulong Title = 21;
        private const ulong Wid = 9001;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();

        public void Dispose() => _h.Dispose();

        private User NewUser(ulong id, bool privateWishlist = false, bool inactive = false, ulong shinden = 0, params (WishlistObjectType Type, ulong Id)[] wishes)
        {
            var user = new User().Default(id, _h.Time.Now());
            user.Shinden = shinden;
            user.GameDeck.WishlistIsPrivate = privateWishlist;
            if (inactive)
            {
                user.MeasureDate = _h.Time.Now().AddMonths(-2);
                user.MessagesCnt = user.MessagesCntAtDate;
                user.GameDeck.LastSignificantActivity = _h.Time.Now().AddDays(-30);
            }
            foreach (var (type, objectId) in wishes)
                user.GameDeck.Wishes.Add(new WishlistObject { Type = type, ObjectId = objectId, ObjectName = "x" });
            return user;
        }

        private async Task SeedAsync()
        {
            using var db = await _h.CreateAsync();
            var owner = NewUser(11, wishes: new[] { (WishlistObjectType.Character, Character) });
            owner.GameDeck.Cards.Add(new Card { Id = Wid, Character = Character, Name = "Gintoki", Title = "Gintama", Tags = new List<Tag>() });
            db.Users.AddRange(owner,
                NewUser(12, shinden: 700, wishes: new[] { (WishlistObjectType.Character, Character), (WishlistObjectType.Title, Title) }),
                NewUser(13, privateWishlist: true, wishes: new[] { (WishlistObjectType.Character, Character), (WishlistObjectType.Title, Title) }),
                NewUser(14, inactive: true, wishes: new[] { (WishlistObjectType.Title, Title), (WishlistObjectType.Character, Character) }),
                NewUser(15, wishes: new[] { (WishlistObjectType.Character, OtherCharacter) }));
            await db.SaveChangesAsync();
        }

        // players seen on the main guild, the rest the bot does not know
        private sealed class TestController : WaifuController
        {
            private readonly Dictionary<ulong, string> _nicks;
            public TestController(WaifuCommandHarness h, Dictionary<ulong, string> nicks)
                : base(null, null, new FakeExecutor(), h.Tags, h.Config, h.Time, h.Shinden, null, null, null) => _nicks = nicks;
            protected override string DiscordNickOf(ulong id) => _nicks.GetValueOrDefault(id);
        }

        private readonly Dictionary<ulong, string> _nicks = new Dictionary<ulong, string> { [11] = "Nick11", [12] = "Nick12", [14] = "Nick14" };

        private WaifuController Controller()
        {
            var controller = ControllerHarness.Attach(new TestController(_h, _nicks));
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("DiscordId", "99") }, "test"));
            return controller;
        }

        [Fact]
        public async Task Card_ListsPublicWishlistsOfItsCharacter_WithActivityAndNames()
        {
            await SeedAsync();
            _h.UserNames[700] = "GraczShinden";

            var wishers = (await Controller().GetCardWishersAsync(Wid)).Value.ToList();

            Assert.Equal(new[] { (11ul, 0ul, "Nick11", true), (12ul, 700ul, "GraczShinden", true), (14ul, 0ul, "Nick14", false) },
                wishers.Select(x => (x.DiscordId, x.ShindenId, x.Name, x.IsActive)));
        }

        [Fact]
        public async Task Character_ListsTheSamePlayersAsItsCard()
        {
            await SeedAsync();

            var byCard = (await Controller().GetCardWishersAsync(Wid)).Value.Select(x => x.DiscordId);
            var byCharacter = (await Controller().GetCharacterWishersAsync(Character)).Value.Select(x => x.DiscordId);

            Assert.Equal(byCard, byCharacter);
            Assert.Equal(new[] { 15ul }, (await Controller().GetCharacterWishersAsync(OtherCharacter)).Value.Select(x => x.DiscordId));
            Assert.Empty((await Controller().GetCharacterWishersAsync(999)).Value);
        }

        [Fact]
        public async Task Names_FallBackToTheServerNick_WhenShindenIsDown()
        {
            await SeedAsync();

            // the harness answers 404 to name lookups until a name is set, like unreachable Shinden
            Assert.Equal("Nick12", (await Controller().GetTitleWishersAsync(Title)).Value.Single(x => x.DiscordId == 12).Name);

            _nicks.Remove(12);
            Assert.Null((await Controller().GetTitleWishersAsync(Title)).Value.Single(x => x.DiscordId == 12).Name);
        }

        [Fact]
        public async Task Names_FallBackToTheServerNick_WhenShindenDoesNotKnowTheAccount()
        {
            await SeedAsync();
            _h.UserNames[701] = "Ktoś inny";

            Assert.Equal("Nick12", (await Controller().GetTitleWishersAsync(Title)).Value.Single(x => x.DiscordId == 12).Name);
        }

        [Fact]
        public async Task Card_Unknown_Returns404_AndNobodyWanting_ReturnsEmpty()
        {
            await SeedAsync();
            using (var db = _h.Open())
            {
                db.Cards.Add(new Card { Id = Wid + 1, Character = 999, Name = "Nikt", Title = "x", GameDeckId = 11, Tags = new List<Tag>() });
                await db.SaveChangesAsync();
            }

            Assert.Equal(404, (await Controller().GetCardWishersAsync(Wid + 100)).Result.StatusOf());
            Assert.Empty((await Controller().GetCardWishersAsync(Wid + 1)).Value);
        }

        [Fact]
        public async Task Title_ListsPublicWishlistsOfTheTitle()
        {
            await SeedAsync();

            var wishers = (await Controller().GetTitleWishersAsync(Title)).Value.OrderBy(x => x.DiscordId).ToList();

            Assert.Equal(new[] { (12ul, 700ul, true), (14ul, 0ul, false) }, wishers.Select(x => (x.DiscordId, x.ShindenId, x.IsActive)));
            Assert.Empty((await Controller().GetTitleWishersAsync(Title + 1)).Value);
        }

        [Theory]
        [InlineData(nameof(WaifuController.GetCardWishersAsync))]
        [InlineData(nameof(WaifuController.GetCharacterWishersAsync))]
        [InlineData(nameof(WaifuController.GetTitleWishersAsync))]
        public void Endpoints_NeedAPlayer(string name)
        {
            var authorize = Assert.Single(typeof(WaifuController).GetMethod(name).GetCustomAttributes(typeof(AuthorizeAttribute), false));
            Assert.Equal("Player", ((AuthorizeAttribute)authorize).Policy);
        }
    }
}
