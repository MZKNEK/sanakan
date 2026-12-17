using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sanakan.Database.Models;
using Sanakan.Database.Models.Configuration;
using Sanakan.Extensions;
using Sanakan.Preconditions;
using Sanakan.Services;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Session.Models;
using Xunit;

namespace Artifacts
{
    public class SearchPreviewTests : IDisposable
    {
        private const ulong Character = 51;
        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();

        public SearchPreviewTests()
        {
            _h.Characters[Character] = "Gintoki Sakata";
        }

        public void Dispose() => _h.Dispose();

        private User NewUser(ulong id, bool wantsCharacter = true, bool privateWishlist = false)
        {
            var user = new User().Default(id, _h.Time.Now());
            user.GameDeck.WishlistIsPrivate = privateWishlist;
            if (wantsCharacter)
                user.GameDeck.Wishes.Add(new WishlistObject { Type = WishlistObjectType.Character, ObjectId = Character, ObjectName = "Gintoki" });
            return user;
        }

        private async Task SeedWishlistsAsync()
        {
            using (var db = await _h.CreateAsync())
            {
                var owner = NewUser(11);
                owner.GameDeck.Cards.Add(new Card { Id = 9001, Character = Character, Name = "Gintoki", Title = "Gintama", Tags = new List<Tag>() });
                db.Users.AddRange(owner, NewUser(12), NewUser(13, privateWishlist: true), NewUser(14, wantsCharacter: false));
                await db.SaveChangesAsync();
            }
        }

        private SearchPreview NewSearch(FakeExecutor executor = null)
        {
            var helper = new Helper(_h.Config, new ListLogger());
            var waifu = new Sanakan.Services.PocketWaifu.Waifu(null, null, null, new ListLogger(), null, null, helper, _h.Time, _h.Shinden, _h.Tags, _h.Config);
            return new SearchPreview(_h.Config, _h.Time, waifu, helper, executor ?? new FakeExecutor { RunImmediately = true }, _h.Shinden, _h.NewSessions(), new ListLogger());
        }

        [Fact]
        public async Task Kcp_ListsPublicWishlistsOfTheCharacterAndRefreshesItsCounter()
        {
            await SeedWishlistsAsync();
            var executor = new FakeExecutor { RunImmediately = true };

            var reply = await _h.RunAsync(5, m => m.WhoWantsCharacterAsync(Character), executor: executor);

            Assert.StartsWith($"**[Gintoki Sakata](https://shinden.pl/character/{Character}) chcą (2):**", reply);
            Assert.Contains("<@11>", reply);
            Assert.Contains("<@12>", reply);
            Assert.DoesNotContain("<@13>", reply);
            Assert.DoesNotContain("<@14>", reply);
            using (var db = _h.Open())
            {
                var count = await db.WishlistCountData.AsQueryable().FirstAsync(x => x.Id == Character);
                Assert.Equal(2, count.Count);
            }
        }

        [Fact]
        public async Task Kcp_SaysWhenNobodyWantsTheCharacter()
        {
            using (var db = await _h.CreateAsync())
            {
                db.Users.Add(NewUser(14, wantsCharacter: false));
                await db.SaveChangesAsync();
            }

            var reply = await _h.RunAsync(5, m => m.WhoWantsCharacterAsync(Character), executor: new FakeExecutor());

            Assert.Equal(SearchPreview.NobodyWantsCharacter, reply);
        }

        [Fact]
        public async Task Kcp_ReportsAnUnknownCharacter()
        {
            using (var db = await _h.CreateAsync()) { }

            var reply = await _h.RunAsync(5, m => m.WhoWantsCharacterAsync(777), executor: new FakeExecutor());

            Assert.Equal(Sanakan.Modules.PocketWaifu.CharacterNotFound(777), reply);
        }

        [Fact]
        public async Task Kc_StillNamesTheCardAndSkipsPrivateWishlists()
        {
            await SeedWishlistsAsync();

            var reply = await _h.RunAsync(5, m => m.WhoWantsCardAsync(9001), executor: new FakeExecutor());

            Assert.StartsWith($"**[Gintoki](https://shinden.pl/character/{Character}) chcą (2):**", reply);
            Assert.DoesNotContain("<@13>", reply);
        }

        [Fact]
        public void WhoWantsPages_KeepsAShortListInOneEmbedAndNumbersLongOnes()
        {
            var single = SearchPreview.WhoWantsPages("**X chcą (2):**", new List<string> { "1: <@11>", "2: <@12>" });
            Assert.Single(single);
            Assert.Equal("**X chcą (2):**\n\n1: <@11>\n2: <@12>", single[0].Description);

            var users = Enumerable.Range(1, 400).Select(i => $"{i}: <@{100000000000000000 + (ulong)i}>").ToList();
            var pages = SearchPreview.WhoWantsPages("**X chcą (400):**", users);
            Assert.True(pages.Count > 1);
            Assert.StartsWith($"**X chcą (400):**\n**[1/{pages.Count}]:**", pages[0].Description);
            Assert.StartsWith($"**[2/{pages.Count}]:**", pages[1].Description);
        }

        [Fact]
        public void ReactionsMapToTheirActions()
        {
            Assert.Equal(PreviewAction.Cards, SearchPreview.ActionFor(new Emoji("🔍")));
            Assert.Equal(PreviewAction.WhoWants, SearchPreview.ActionFor(new Emoji("🙋")));
            Assert.Equal(PreviewAction.Wishlist, SearchPreview.ActionFor(new Emoji("💚")));
            Assert.Null(SearchPreview.ActionFor(new Emoji("❤")));
        }

        [Fact]
        public void AlterLinkSearchesCardsOfTheCharacter()
            => Assert.Equal("https://alter.sanakan.pl/cards/search?q=91&mode=charId&sort=11&dir=desc", SearchPreview.AlterCharacterCardsUrl(91));

        [Fact]
        public void Legend_ExplainsTheReactionsBelowTheExistingFooter()
        {
            Assert.Equal("Reakcje (2 min): 🔍 karty · 🙋 kto chce · 💚 dodaj do listy życzeń", SearchPreview.Legend(SearchPreview.CharacterActions));
            Assert.Equal("Reakcje (2 min): 🙋 kto chce · 💚 dodaj do listy życzeń", SearchPreview.Legend(SearchPreview.TitleActions));

            var character = new EmbedBuilder { Title = "Gintoki", Description = "opis", ImageUrl = "https://example.com/a.jpg", Url = "https://shinden.pl/character/51" }
                .AddField("Płeć", "Mężczyzna", true).Build();
            var withLegend = SearchPreview.WithLegend(character, SearchPreview.CharacterActions);
            Assert.Equal(SearchPreview.Legend(SearchPreview.CharacterActions), withLegend.Footer?.Text);
            Assert.Equal(character.Title, withLegend.Title);
            Assert.Equal(character.Description, withLegend.Description);
            Assert.Equal(character.Image?.Url, withLegend.Image?.Url);
            Assert.Equal(character.Url, withLegend.Url);
            Assert.Equal("Mężczyzna", Assert.Single(withLegend.Fields).Value);

            var title = new EmbedBuilder { Title = "Gintama", Footer = new EmbedFooterBuilder { Text = "4/4/2006 - 3/25/2010" } }.Build();
            Assert.Equal($"4/4/2006 - 3/25/2010\n{SearchPreview.Legend(SearchPreview.TitleActions)}",
                SearchPreview.WithLegend(title, SearchPreview.TitleActions).Footer?.Text);
        }

        [Fact]
        public void FitToEmbedLimit_ShortensTheLongestTextsAndKeepsTheShortOnes()
        {
            var small = new EmbedBuilder { Title = "T", Description = "opis" }.AddField("a", "b");
            Assert.Equal("opis", small.FitToEmbedLimit().Description);

            var byDescription = new EmbedBuilder { Description = new string('d', 4000) }.AddField("a", new string('f', 1000)).AddField("b", new string('g', 1000));
            byDescription.FitToEmbedLimit();
            Assert.Equal(EmbedBuilder.MaxEmbedLength, byDescription.Length);
            Assert.EndsWith("...", byDescription.Description);
            Assert.Equal(1000, byDescription.Fields[0].Value.ToString().Length);

            var byFields = new EmbedBuilder { Description = "krótki" };
            for (var i = 0; i < 8; i++)
                byFields.AddField($"pole {i}", new string('x', 1000 - i));
            byFields.FitToEmbedLimit();
            Assert.True(byFields.Length <= EmbedBuilder.MaxEmbedLength);
            Assert.Equal("krótki", byFields.Description);
            byFields.Build();
        }

        [Fact]
        public async Task Previews_FitDiscordLimitsWithTheLegendEvenForHeavilyTaggedTitles()
        {
            var categories = new Newtonsoft.Json.Linq.JObject();
            for (var c = 0; c < 12; c++)
            {
                var items = new Newtonsoft.Json.Linq.JArray(Enumerable.Range(0, 80).Select(i => new Newtonsoft.Json.Linq.JObject
                {
                    ["tag_id"] = (c * 100 + i).ToString(), ["tag_name"] = $"Bardzo długi tag numer {i}", ["national_name"] = null,
                }));
                categories[$"cat{c}"] = new Newtonsoft.Json.Linq.JObject { ["name"] = $"Kategoria {c}", ["items"] = items };
            }
            _h.TitleInfos[Title] = new Newtonsoft.Json.Linq.JObject
            {
                ["title_id"] = Title.ToString(), ["type"] = "Anime", ["title"] = new string('G', 400),
                ["description"] = new Newtonsoft.Json.Linq.JObject { ["description_id"] = "1", ["description"] = new string('o', 5000), ["lang_code"] = "pl" },
                ["anime"] = new Newtonsoft.Json.Linq.JObject { ["anime_type"] = "TV", ["episodes"] = "201" },
                ["title_other"] = new Newtonsoft.Json.Linq.JArray(Enumerable.Range(0, 100).Select(i => new Newtonsoft.Json.Linq.JObject { ["title"] = $"Inny tytuł {i}", ["lang"] = "en", ["title_type"] = "alternative" })),
                ["tags"] = categories,
            };
            var title = await _h.Shinden.GetInfoFromTitleAsync(Title);

            var embed = SearchPreview.WithLegend(title.ToEmbed(), SearchPreview.TitleActions);

            Assert.True(embed.Length <= EmbedBuilder.MaxEmbedLength);
            Assert.True(embed.Description.Length > 300, $"description cut to {embed.Description.Length}");
            Assert.EndsWith(SearchPreview.Legend(SearchPreview.TitleActions), embed.Footer?.Text);
            Assert.Contains(embed.Fields, x => x.Name == "Id" && x.Value == Title.ToString());

            using (var db = await _h.CreateAsync()) { }
            var character = SearchPreview.WithLegend((await _h.Shinden.GetCharacterInfoAsync(Character)).ToEmbed(), SearchPreview.CharacterActions);
            Assert.True(character.Length <= EmbedBuilder.MaxEmbedLength);
            Assert.Equal(SearchPreview.Legend(SearchPreview.CharacterActions), character.Footer?.Text);
        }

        [Fact]
        public async Task PreviewSession_RemovesTheLegendWhenItEnds()
        {
            var message = new Mock<IUserMessage>();
            var original = new EmbedBuilder { Title = "Gintama" }.Build();
            var session = new PreviewSession(SocketTestObjects.User(14), message.Object, SearchPreview.TitleActions, (a, ch, u) => Task.CompletedTask, original);

            await session.DisposeAsync();

            var modify = Assert.Single(message.Invocations, x => x.Method.Name == "ModifyAsync");
            var props = new MessageProperties();
            ((Action<MessageProperties>)modify.Arguments[0])(props);
            Assert.Same(original, props.Embed.Value);
        }

        [Fact]
        public void AlterLinkSearchesTheTitleAsText()
        {
            Assert.Equal("https://alter.sanakan.pl/cards/search?q=gintama+22&mode=text", SearchPreview.AlterTextSearchUrl("gintama 22"));
            Assert.Equal("https://alter.sanakan.pl/cards/search?q=Re%3AZero+%26+co&mode=text", SearchPreview.AlterTextSearchUrl("Re:Zero & co"));
        }

        private const ulong Title = 1178;

        private async Task SeedTitleAsync()
        {
            _h.TitleInfos[Title] = new Newtonsoft.Json.Linq.JObject
            {
                ["title_id"] = Title.ToString(), ["type"] = "Anime", ["title"] = "Gintama", ["anime"] = new Newtonsoft.Json.Linq.JObject { ["anime_type"] = "TV" }, ["tags"] = new Newtonsoft.Json.Linq.JArray(),
            };
            using (var db = _h.Open())
            {
                var deck = await db.GameDecks.Include(x => x.Wishes).FirstAsync(x => x.Id == 12);
                deck.Wishes.Add(new WishlistObject { Type = WishlistObjectType.Title, ObjectId = Title, ObjectName = "Gintama" });
                var hidden = await db.GameDecks.Include(x => x.Wishes).FirstAsync(x => x.Id == 13);
                hidden.Wishes.Add(new WishlistObject { Type = WishlistObjectType.Title, ObjectId = Title, ObjectName = "Gintama" });
                await db.SaveChangesAsync();
            }
        }

        [Fact]
        public async Task TitleWhoWantsReaction_ListsPublicWishlistsInDmOutsideTheWaifuChannel()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            await SeedTitleAsync();
            var channel = Channel(OtherChannel);
            var (player, dm) = Player(5);
            var info = await _h.Shinden.GetInfoFromTitleAsync(Title);

            await NewSearch().RunTitleActionAsync(PreviewAction.WhoWants, channel.Object, player.Object, info);

            Assert.Empty(Sent(channel));
            var sent = Assert.Single(Sent(dm));
            Assert.StartsWith("**Karty z Gintama chcą (1):**", sent);
            Assert.Contains("<@12>", sent);
            Assert.DoesNotContain("<@13>", sent);
        }

        [Fact]
        public async Task TitleWishlistReaction_AddsTheTitle()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            await SeedTitleAsync();
            var channel = Channel(WaifuChannel);
            var (player, _) = Player(14);
            var info = await _h.Shinden.GetInfoFromTitleAsync(Title);

            await NewSearch().RunTitleActionAsync(PreviewAction.Wishlist, channel.Object, player.Object, info);

            Assert.Equal("<@14> dodał do listy życzeń: Gintama", Assert.Single(Sent(channel)));
            using (var db = _h.Open())
            {
                var wish = Assert.Single(await db.Set<WishlistObject>().AsQueryable().Where(x => x.GameDeckId == 14).ToListAsync());
                Assert.Equal(Title, wish.ObjectId);
                Assert.Equal(WishlistObjectType.Title, wish.Type);
            }
        }

        [Fact]
        public async Task TitlePreviewSession_IgnoresTheCardsReaction()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            await SeedTitleAsync();
            var channel = Channel(WaifuChannel);
            var message = new Mock<IUserMessage>();
            message.SetupGet(x => x.Id).Returns(600);
            var player = SocketTestObjects.User(14);
            var info = await _h.Shinden.GetInfoFromTitleAsync(Title);
            var search = NewSearch();
            var session = new PreviewSession(player, message.Object, SearchPreview.TitleActions, (a, ch, u) => search.RunTitleActionAsync(a, ch, u, info));

            async Task<bool> React(IEmote emote)
                => await session.GetExecutable(new Sanakan.Services.Session.SessionContext(channel.Object, player, message.Object, null, SocketTestObjects.Reaction(emote), true)).ExecuteAsync(null);

            Assert.False(await React(SearchPreview.CardsEmote));
            Assert.Empty(Sent(channel));
            Assert.False(await React(SearchPreview.WhoWantsEmote));
            Assert.True(await React(SearchPreview.WishlistEmote));
            Assert.Equal(2, Sent(channel).Count);

            await session.DisposeAsync();
            message.Verify(x => x.RemoveAllReactionsForEmoteAsync(It.IsAny<IEmote>(), It.IsAny<RequestOptions>()), Times.Exactly(2));
        }

        private const ulong Guild = 7001;
        private const ulong WaifuChannel = 7002;
        private const ulong OtherChannel = 7003;

        private async Task SeedGuildAsync()
        {
            using (var db = _h.Open())
            {
                var options = new GuildOptions { Id = Guild, WaifuConfig = new Sanakan.Database.Models.Configuration.Waifu() };
                options.WaifuConfig.CommandChannels.Add(new WaifuCommandChannel { Channel = WaifuChannel });
                db.Guilds.Add(options);
                await db.SaveChangesAsync();
            }
        }

        private static Mock<ITextChannel> Channel(ulong id)
        {
            var channel = new Mock<ITextChannel>();
            channel.SetupGet(x => x.Id).Returns(id);
            channel.SetupGet(x => x.GuildId).Returns(Guild);
            channel.SetReturnsDefault(Task.FromResult(Mock.Of<IUserMessage>()));
            return channel;
        }

        private static (Mock<IGuildUser> User, Mock<IDMChannel> Dm) Player(ulong id, bool admin = false)
        {
            var dm = new Mock<IDMChannel>();
            dm.SetReturnsDefault(Task.FromResult(Mock.Of<IUserMessage>()));
            var user = new Mock<IGuildUser>();
            user.SetupGet(x => x.Id).Returns(id);
            user.SetupGet(x => x.Mention).Returns($"<@{id}>");
            user.SetupGet(x => x.Username).Returns($"gracz{id}");
            user.SetupGet(x => x.GuildPermissions).Returns(admin ? GuildPermissions.All : GuildPermissions.None);
            user.Setup(x => x.CreateDMChannelAsync(It.IsAny<RequestOptions>())).ReturnsAsync(dm.Object);
            return (user, dm);
        }

        private static List<string> Sent<T>(Mock<T> channel) where T : class, IMessageChannel
            => channel.Invocations.ToList().Where(x => x.Method.Name == "SendMessageAsync").SelectMany(x => x.Arguments).OfType<Embed>().Select(x => x.Description).ToList();

        [Fact]
        public async Task WaifuChannelCheck_FollowsTheCommandPrecondition()
        {
            using (var db = await _h.CreateAsync()) { }
            await SeedGuildAsync();
            var (player, _) = Player(1);
            var (admin, _) = Player(2, admin: true);

            Assert.True(await RequireWaifuCommandChannel.IsAllowedAsync(_h.Config, Channel(WaifuChannel).Object, player.Object));
            Assert.False(await RequireWaifuCommandChannel.IsAllowedAsync(_h.Config, Channel(OtherChannel).Object, player.Object));
            Assert.True(await RequireWaifuCommandChannel.IsAllowedAsync(_h.Config, Channel(OtherChannel).Object, admin.Object));
            Assert.True(await RequireWaifuCommandChannel.IsAllowedAsync(_h.Config, Mock.Of<IDMChannel>(), player.Object));
        }

        [Fact]
        public async Task CardsReaction_AnswersOnTheWaifuChannel()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            var channel = Channel(WaifuChannel);
            var (player, dm) = Player(5);
            var info = await _h.Shinden.GetCharacterInfoAsync(Character);

            await NewSearch().RunCharacterActionAsync(PreviewAction.Cards, channel.Object, player.Object, info);

            var sent = Assert.Single(Sent(channel));
            Assert.StartsWith(SearchPreview.CardsHeader(info), sent);
            Assert.Empty(Sent(dm));
        }

        [Fact]
        public async Task WhoWantsReaction_GoesToDmOutsideTheWaifuChannel()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            var channel = Channel(OtherChannel);
            var (player, dm) = Player(5);
            var info = await _h.Shinden.GetCharacterInfoAsync(Character);

            await NewSearch().RunCharacterActionAsync(PreviewAction.WhoWants, channel.Object, player.Object, info);

            Assert.Empty(Sent(channel));
            var sent = Assert.Single(Sent(dm));
            Assert.StartsWith($"**[Gintoki Sakata](https://shinden.pl/character/{Character}) chcą (2):**", sent);
        }

        [Fact]
        public async Task WishlistReaction_AddsTheCharacterOnce()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            var channel = Channel(WaifuChannel);
            var (player, _) = Player(14);
            var info = await _h.Shinden.GetCharacterInfoAsync(Character);
            var search = NewSearch();

            await search.RunCharacterActionAsync(PreviewAction.Wishlist, channel.Object, player.Object, info);
            await search.RunCharacterActionAsync(PreviewAction.Wishlist, channel.Object, player.Object, info);

            var sent = Sent(channel);
            Assert.Equal(2, sent.Count);
            Assert.Equal("<@14> dodał do listy życzeń: Gintoki Sakata", sent[0]);
            Assert.Equal("<@14> już masz Gintoki Sakata na liście życzeń!", sent[1]);
            using (var db = _h.Open())
            {
                var wishes = await db.Set<WishlistObject>().AsQueryable().Where(x => x.GameDeckId == 14).ToListAsync();
                var wish = Assert.Single(wishes);
                Assert.Equal(Character, wish.ObjectId);
                Assert.Equal(WishlistObjectType.Character, wish.Type);
            }
        }

        [Fact]
        public async Task PreviewSession_RunsEachReactionOnceOnlyOnItsMessageForTwoMinutes()
        {
            await SeedWishlistsAsync();
            await SeedGuildAsync();
            var channel = Channel(WaifuChannel);
            var message = new Mock<IUserMessage>();
            message.SetupGet(x => x.Id).Returns(500);
            var other = new Mock<IUserMessage>();
            other.SetupGet(x => x.Id).Returns(501);
            var player = SocketTestObjects.User(14);
            var info = await _h.Shinden.GetCharacterInfoAsync(Character);
            var search = NewSearch();
            var session = new PreviewSession(player, message.Object, SearchPreview.CharacterActions, (a, ch, u) => search.RunCharacterActionAsync(a, ch, u, info));

            async Task<bool> React(IUserMessage msg, IEmote emote)
                => await session.GetExecutable(new Sanakan.Services.Session.SessionContext(channel.Object, player, msg, null, SocketTestObjects.Reaction(emote), true)).ExecuteAsync(null);

            Assert.Equal(120000, session.TimeoutMs);
            Assert.False(await React(other.Object, SearchPreview.CardsEmote));
            Assert.False(await React(message.Object, new Emoji("❤")));
            Assert.Empty(Sent(channel));

            Assert.False(await React(message.Object, SearchPreview.CardsEmote));
            Assert.False(await React(message.Object, SearchPreview.CardsEmote));
            Assert.Single(Sent(channel));

            Assert.False(await React(message.Object, SearchPreview.WhoWantsEmote));
            Assert.True(await React(message.Object, SearchPreview.WishlistEmote));
            Assert.Equal(3, Sent(channel).Count);

            await session.DisposeAsync();
            message.Verify(x => x.RemoveAllReactionsForEmoteAsync(It.IsAny<IEmote>(), It.IsAny<RequestOptions>()), Times.Exactly(3));
        }

        [Fact]
        public async Task WishlistReaction_ReportsAFullQueue()
        {
            await SeedWishlistsAsync();
            var channel = Channel(WaifuChannel);
            var (player, _) = Player(14);
            var info = await _h.Shinden.GetCharacterInfoAsync(Character);

            await NewSearch(new FakeExecutor { Accept = false }).RunCharacterActionAsync(PreviewAction.Wishlist, channel.Object, player.Object, info);

            Assert.Equal($"<@14> {SearchPreview.WishlistAddFailed}", Assert.Single(Sent(channel)));
        }
    }
}
