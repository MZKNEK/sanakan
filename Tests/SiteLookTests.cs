using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    // the look of the waifu site profile: the API follows the kolor/tło/szczegół strony commands
    public class SiteLookTests : System.IDisposable
    {
        private const ulong Player = 10;
        private const ulong Twin = 11;
        private const string Background = "https://i.imgur.com/background.png";
        private const string Foreground = "https://i.imgur.com/foreground.png";

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();
        private readonly FakeExecutor _executor = new FakeExecutor { RunImmediately = true };
        private readonly ImageHost _host = new ImageHost();

        public void Dispose() => _h.Dispose();

        private sealed class ImageHost : HttpMessageHandler
        {
            public string MediaType { get; set; } = "image/png";
            public int Requests;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(MediaType);
                return Task.FromResult(response);
            }
        }

        private ImageProcessing Images() => new ImageProcessing(null, null, handler: _host);

        private async Task SeedAsync(long tc, string color = null, string background = null, string foreground = null)
        {
            using var db = await _h.CreateAsync();
            foreach (var id in new[] { Player, Twin })
            {
                var user = new User().Default(id, _h.Time.Now());
                user.TcCnt = tc;
                user.GameDeck.ForegroundColor = color;
                user.GameDeck.BackgroundImageUrl = background;
                user.GameDeck.ForegroundImageUrl = foreground;
                db.Users.Add(user);
            }
            await db.SaveChangesAsync();
        }

        private PlayerController Controller(ulong discordId = Player)
        {
            var controller = new PlayerController(_h.Config, _h.Time, _executor, _h.Tags, null, null, _h.Shinden, null, Images());
            ControllerHarness.Attach(controller);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("DiscordId", discordId.ToString()) }, "test"));
            return controller;
        }

        private (long Tc, string Color, string Background, string Foreground, int BackgroundPosition, int ForegroundPosition) State(ulong id)
        {
            using var db = _h.Open();
            var u = db.Users.AsNoTracking().Include(x => x.GameDeck).Single(x => x.Id == id);
            return (u.TcCnt, u.GameDeck.ForegroundColor, u.GameDeck.BackgroundImageUrl, u.GameDeck.ForegroundImageUrl,
                u.GameDeck.BackgroundPosition, u.GameDeck.ForegroundPosition);
        }

        private static UserSiteLookChange Change(IActionResult result) => Assert.IsType<UserSiteLookChange>(Assert.IsType<OkObjectResult>(result).Value);

        [Theory]
        [InlineData(SiteLook.Part.Color, "#dc5341", 1000)]
        [InlineData(SiteLook.Part.Background, Background, 2000)]
        [InlineData(SiteLook.Part.Foreground, Foreground, 500)]
        public void Set_ChargesOnlyTheFirstTime(SiteLook.Part part, string value, int price)
        {
            var user = new User().Default(Player, System.DateTime.Now);
            user.TcCnt = price;

            Assert.Equal(price, SiteLook.Cost(user.GameDeck, part));
            Assert.Equal(new SiteLook.Result(SiteLook.Error.None, price), SiteLook.Set(user, part, value));
            Assert.Equal(0L, user.TcCnt);

            Assert.Equal(0, SiteLook.Cost(user.GameDeck, part));
            Assert.Equal(new SiteLook.Result(SiteLook.Error.None, 0), SiteLook.Set(user, part, value));
            Assert.Equal(0L, user.TcCnt);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("dc5341")]
        [InlineData("#dc534")]
        [InlineData("#gggggg")]
        [InlineData("red")]
        public void Set_InvalidColor_ChangesNothing(string color)
        {
            var user = new User().Default(Player, System.DateTime.Now);
            user.TcCnt = 5000;

            Assert.Equal(SiteLook.Error.InvalidColor, SiteLook.Set(user, SiteLook.Part.Color, color).Error);
            Assert.Equal((5000L, (string)null), (user.TcCnt, user.GameDeck.ForegroundColor));
        }

        [Fact]
        public async Task Command_Color_Costs1000Once_ThenChangesForFree()
        {
            await SeedAsync(tc: 1500);

            Assert.Contains("Zmieniono kolor", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundColorAsync("#dc5341")));
            Assert.Equal((500L, "#dc5341"), (State(Player).Tc, State(Player).Color));

            Assert.Contains("Zmieniono kolor", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundColorAsync("#fff")));
            Assert.Equal((500L, "#fff"), (State(Player).Tc, State(Player).Color));
        }

        [Fact]
        public async Task Command_Color_SetBeforeTheChange_IsFree()
        {
            // players who paid the old 200 TC per change already have a color
            await SeedAsync(tc: 0, color: "#000000");

            Assert.Contains("Zmieniono kolor", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundColorAsync("#dc5341")));
            Assert.Equal((0L, "#dc5341"), (State(Player).Tc, State(Player).Color));
        }

        [Fact]
        public async Task Command_Color_NotEnoughTcOrInvalid_ChangesNothing()
        {
            await SeedAsync(tc: 999);

            Assert.Contains("nie posiadasz wystarczającej liczby TC", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundColorAsync("#dc5341")));
            Assert.Contains("Nie wykryto koloru", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundColorAsync("czerwony")));
            Assert.Equal((999L, (string)null), (State(Player).Tc, State(Player).Color));
        }

        [Fact]
        public async Task Command_Images_ChargeOnce()
        {
            await SeedAsync(tc: 2600);

            Assert.Contains("Zmieniono tło", await _h.RunAsync(Player, m => m.ChangeWaifuSiteBackgroundAsync(Background), img: Images()));
            Assert.Contains("Zmieniono szczegół", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundAsync(Foreground), img: Images()));
            Assert.Equal(100L, State(Player).Tc);

            Assert.Contains("Zmieniono tło", await _h.RunAsync(Player, m => m.ChangeWaifuSiteBackgroundAsync(Foreground), img: Images()));
            Assert.Contains("Zmieniono szczegół", await _h.RunAsync(Player, m => m.ChangeWaifuSiteForegroundAsync(Background), img: Images()));
            Assert.Equal((100L, Foreground, Background), (State(Player).Tc, State(Player).Background, State(Player).Foreground));
        }

        [Fact]
        public async Task Command_Image_NotEnoughTcOrBadHost_ChangesNothing()
        {
            await SeedAsync(tc: 1999);

            Assert.Contains("nie posiadasz wystarczającej liczby TC", await _h.RunAsync(Player, m => m.ChangeWaifuSiteBackgroundAsync(Background), img: Images()));
            Assert.Contains("Dozwolone są obrazki z", await _h.RunAsync(Player, m => m.ChangeWaifuSiteBackgroundAsync("https://example.com/x.png"), img: Images()));
            Assert.Equal((1999L, (string)null), (State(Player).Tc, State(Player).Background));
        }

        [Fact]
        public async Task Api_GetSite_ShowsLookCostsAndBalance()
        {
            await SeedAsync(tc: 700, color: "#abc");

            var look = Assert.IsType<UserSiteLook>(Assert.IsType<OkObjectResult>(await Controller().GetSiteLookAsync()).Value);

            Assert.Equal(("#abc", (string)null, (string)null, 35, 0), (look.Color, look.BackgroundImageUrl, look.ForegroundImageUrl, look.BackgroundPosition, look.ForegroundPosition));
            Assert.Equal((0, 2000, 500, 700L), (look.ColorCost, look.BackgroundCost, look.ForegroundCost, look.Tc));
        }

        [Fact]
        public async Task Api_Color_ChargesOnce_ThenARetryOrChangeIsFree()
        {
            await SeedAsync(tc: 1200);

            var first = Change(await Controller().SetSiteColorAsync("#dc5341"));
            Assert.Equal((1000, 200L, "#dc5341", 0), (first.Cost, first.Look.Tc, first.Look.Color, first.Look.ColorCost));

            var again = Change(await Controller().SetSiteColorAsync("#dc5341"));
            var other = Change(await Controller().SetSiteColorAsync("#123456"));
            Assert.Equal((0, 0, 200L), (again.Cost, other.Cost, other.Look.Tc));
            Assert.Equal((200L, "#123456"), (State(Player).Tc, State(Player).Color));
        }

        [Fact]
        public async Task Api_SameStateAsTheCommands()
        {
            await SeedAsync(tc: 4000);

            Assert.Equal(200, (await Controller().SetSiteColorAsync("#dc5341")).StatusOf());
            Assert.Equal(200, (await Controller().SetSiteBackgroundAsync(Background)).StatusOf());
            Assert.Equal(200, (await Controller().SetSiteForegroundAsync(Foreground)).StatusOf());
            Assert.Equal(200, (await Controller().SetSiteBackgroundPositionAsync(65)).StatusOf());
            Assert.Equal(200, (await Controller().SetSiteForegroundPositionAsync(78)).StatusOf());

            await _h.RunAsync(Twin, m => m.ChangeWaifuSiteForegroundColorAsync("#dc5341"));
            await _h.RunAsync(Twin, m => m.ChangeWaifuSiteBackgroundAsync(Background), img: Images());
            await _h.RunAsync(Twin, m => m.ChangeWaifuSiteForegroundAsync(Foreground), img: Images());
            await _h.RunAsync(Twin, m => m.ChangeWaifuSiteBackgroundPositionAsync(65));
            await _h.RunAsync(Twin, m => m.ChangeWaifuSiteForegroundPositionAsync(78));

            Assert.Equal((500L, "#dc5341", Background, Foreground, 65, 78), State(Player));
            Assert.Equal(State(Player), State(Twin));
        }

        [Fact]
        public async Task Api_NotEnoughTc_TellsCostAndBalance_AndChangesNothing()
        {
            await SeedAsync(tc: 1999);

            var color = await Controller().SetSiteColorAsync("#dc5341");
            var background = await Controller().SetSiteBackgroundAsync(Background);

            Assert.Equal(200, color.StatusOf());
            Assert.Equal(409, background.StatusOf());
            Assert.Equal(PlayerController.NotEnoughTcCode, ApiBody.Code(background));
            Assert.Equal((2000, 999L), (ApiBody.Detail(background, "cost"), ApiBody.Detail(background, "tc")));
            Assert.Equal((999L, "#dc5341", (string)null), (State(Player).Tc, State(Player).Color, State(Player).Background));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("dc5341")]
        [InlineData("#dc53411")]
        public async Task Api_InvalidColor_IsRefused(string color)
        {
            await SeedAsync(tc: 5000);

            var result = await Controller().SetSiteColorAsync(color);

            Assert.Equal(400, result.StatusOf());
            Assert.Equal(PlayerController.InvalidColorCode, ApiBody.Code(result));
            Assert.Equal((5000L, (string)null), (State(Player).Tc, State(Player).Color));
        }

        [Fact]
        public async Task Api_BadImage_IsRefusedWithoutCharging()
        {
            await SeedAsync(tc: 5000);

            var host = await Controller().SetSiteBackgroundAsync("https://example.com/x.png");
            Assert.Equal(400, host.StatusOf());
            Assert.Equal("blacklisted_host", ApiBody.Code(host));
            Assert.Contains("i.imgur.com", (IEnumerable<string>)ApiBody.Detail(host, "allowedHosts"));
            Assert.Equal(0, _host.Requests);

            Assert.Equal("not_url", ApiBody.Code(await Controller().SetSiteForegroundAsync("obrazek")));
            Assert.Equal("not_url", ApiBody.Code(await Controller().SetSiteForegroundAsync(null)));
            Assert.Equal("wrong_extension", ApiBody.Code(await Controller().SetSiteForegroundAsync("https://i.imgur.com/x")));

            _host.MediaType = "text/html";
            Assert.Equal("wrong_extension", ApiBody.Code(await Controller().SetSiteForegroundAsync(Foreground)));

            Assert.Equal((5000L, (string)null, (string)null), (State(Player).Tc, State(Player).Background, State(Player).Foreground));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(101)]
        public async Task Api_PositionOutOfRange_IsRefused(int position)
        {
            await SeedAsync(tc: 0);

            foreach (var result in new[] { await Controller().SetSiteBackgroundPositionAsync(position), await Controller().SetSiteForegroundPositionAsync(position) })
            {
                Assert.Equal(400, result.StatusOf());
                Assert.Equal(PlayerController.InvalidPositionCode, ApiBody.Code(result));
            }
            Assert.Equal((35, 0), (State(Player).BackgroundPosition, State(Player).ForegroundPosition));
        }

        [Fact]
        public async Task Api_PositionsAreFreeAtTheEdges()
        {
            await SeedAsync(tc: 0);

            Assert.Equal(0, Change(await Controller().SetSiteBackgroundPositionAsync(0)).Cost);
            Assert.Equal(0, Change(await Controller().SetSiteForegroundPositionAsync(100)).Cost);
            Assert.Equal((0L, 0, 100), (State(Player).Tc, State(Player).BackgroundPosition, State(Player).ForegroundPosition));
        }

        [Fact]
        public async Task Api_UnknownUser_IsNotFound()
        {
            await SeedAsync(tc: 5000);

            Assert.Equal(404, (await Controller(555).SetSiteColorAsync("#dc5341")).StatusOf());
            Assert.Equal(404, (await Controller(555).SetSiteBackgroundAsync(Background)).StatusOf());
            Assert.Equal(404, (await Controller(555).GetSiteLookAsync()).StatusOf());
        }
    }
}
