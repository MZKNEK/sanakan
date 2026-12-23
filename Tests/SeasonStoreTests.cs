using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sanakan.Config.Model;
using Sanakan.Database.Models;
using Sanakan.Services.Cache;
using Sanakan.Services.PocketWaifu;
using Sanakan.ShindenCompat.Models;
using Sanakan.ShindenCompat.Models.Entities;
using Xunit;

namespace Artifacts
{
    public class SeasonStoreTests
    {
        private static readonly TimeSpan Day = TimeSpan.FromDays(1);
        private static readonly TimeSpan Retry = TimeSpan.FromMinutes(5);
        private static readonly DateTime Autumn = new DateTime(2026, 11, 7, 12, 0, 0);
        private static readonly DateTime Winter = new DateTime(2027, 1, 3, 12, 0, 0);

        private static List<ulong> Ids(params ulong[] ids) => ids.ToList();

        private static CurrentSeason Data(List<ulong> titles, List<ulong> characters, int? year = null, AnimeSeason? season = null)
            => new CurrentSeason { Titles = titles, Characters = characters, Year = year, Season = season };

        private static Func<Task<CurrentSeason>> Returns(List<ulong> titles, List<ulong> characters, Action onCall = null) => Returns(Data(titles, characters), onCall);

        private static Func<Task<CurrentSeason>> Returns(CurrentSeason value, Action onCall = null) => () =>
        {
            onCall?.Invoke();
            return Task.FromResult(value);
        };

        private static Func<Task<CurrentSeason>> Throws(Action onCall = null) => () =>
        {
            onCall?.Invoke();
            throw new Exception("NotFound");
        };

        private static SeasonStore NewStore() => new SeasonStore(Day, Retry);

        [Theory]
        [InlineData(1, AnimeSeason.Winter)]
        [InlineData(3, AnimeSeason.Winter)]
        [InlineData(4, AnimeSeason.Spring)]
        [InlineData(7, AnimeSeason.Summer)]
        [InlineData(10, AnimeSeason.Autumn)]
        [InlineData(12, AnimeSeason.Autumn)]
        public void Season_FollowsCalendarQuarters(int month, AnimeSeason expected)
        {
            Assert.Equal(expected, SeasonSnapshot.Of(new DateTime(2026, month, 15)).Season);
        }

        [Theory]
        [InlineData("2026-autumn", 2026, AnimeSeason.Autumn)]
        [InlineData("2026-fall", 2026, AnimeSeason.Autumn)]
        [InlineData(" 2026-FALL ", 2026, AnimeSeason.Autumn)]
        [InlineData("2027-winter", 2027, AnimeSeason.Winter)]
        [InlineData("2027-Spring", 2027, AnimeSeason.Spring)]
        public void Key_IsParsed(string key, int year, AnimeSeason season)
        {
            Assert.True(SeasonSnapshot.TryParseKey(key, out var y, out var s));
            Assert.Equal(year, y);
            Assert.Equal(season, s);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("2026")]
        [InlineData("2026-3")]
        [InlineData("2026-monsoon")]
        [InlineData("abc-fall")]
        [InlineData("2026-fall-x")]
        [InlineData("99999-fall")]
        [InlineData("2026-winter,summer")]
        [InlineData("2026- fall")]
        public void InvalidKey_IsRejected(string key)
        {
            Assert.False(SeasonSnapshot.TryParseKey(key, out _, out _));
        }

        [Fact]
        public void Season_HasStableKeyAndPolishName()
        {
            var season = new SeasonSnapshot { Year = 2026, Season = AnimeSeason.Autumn };

            Assert.Equal("2026-autumn", season.Key);
            Assert.Equal("jesień 2026", season.Name());
        }

        [Fact]
        public async Task Current_Untagged_IsNamedByCalendarWithoutDuplicates()
        {
            var season = await NewStore().GetCurrentAsync(Returns(Ids(1, 2, 2), Ids(10, 10, 11)), Autumn);

            Assert.Equal("2026-autumn", season.Key);
            Assert.Equal(Ids(1, 2), season.Titles);
            Assert.Equal(Ids(10, 11), season.Characters);
            Assert.Equal(Autumn, season.UpdatedAt);
        }

        [Fact]
        public async Task Current_TaggedByShinden_WinsOverCalendar()
        {
            var season = await NewStore().GetCurrentAsync(Returns(Data(Ids(1), Ids(10), 2027, AnimeSeason.Winter)), new DateTime(2026, 12, 28));

            Assert.Equal("2027-winter", season.Key);
        }

        [Fact]
        public async Task Current_FetchesOncePerDayAndReplacesTheList()
        {
            var store = NewStore();
            int calls = 0;

            await store.GetCurrentAsync(Returns(Ids(1), Ids(10), () => calls++), Autumn);
            var season = await store.GetCurrentAsync(Returns(Ids(1), Ids(11), () => calls++), Autumn.AddHours(23));
            Assert.Equal(1, calls);
            Assert.Equal(Ids(10), season.Characters);

            season = await store.GetCurrentAsync(Returns(Ids(1), Ids(11), () => calls++), Autumn.Add(Day));
            Assert.Equal(2, calls);
            Assert.Equal(Ids(11), season.Characters);
        }

        [Fact]
        public async Task Current_Force_FetchesEvenWhenFresh()
        {
            var store = NewStore();
            int calls = 0;
            await store.GetCurrentAsync(Returns(Ids(1), Ids(10), () => calls++), Autumn);

            var season = await store.GetCurrentAsync(Returns(Ids(1), Ids(11), () => calls++), Autumn.AddMinutes(1), force: true);

            Assert.Equal(2, calls);
            Assert.Equal(Ids(11), season.Characters);
            Assert.Same(season, store.Current);
        }

        [Fact]
        public async Task Current_FailedOrEmptyRefresh_KeepsSeasonAndWaits()
        {
            var store = NewStore();
            int calls = 0;
            await store.GetCurrentAsync(Returns(Ids(1), Ids(10)), Autumn);

            var later = Autumn.Add(Day);
            Assert.Equal(Ids(10), (await store.GetCurrentAsync(Throws(() => calls++), later)).Characters);
            Assert.Equal("NotFound", store.LastError);
            Assert.Equal(later, store.FailedAt);
            Assert.Equal(Ids(10), (await store.GetCurrentAsync(Throws(() => calls++), later.AddMinutes(4))).Characters);
            Assert.Equal(1, calls);

            Assert.Equal(Ids(10), (await store.GetCurrentAsync(Returns(Ids(), Ids(), () => calls++), later.Add(Retry))).Characters);
            Assert.Equal(2, calls);
            Assert.Equal(SeasonStore.Empty, store.LastError);
        }

        [Fact]
        public async Task Current_WithoutDataAndConnection_ReturnsNull()
        {
            var store = NewStore();

            Assert.Null(await store.GetCurrentAsync(Throws(), Autumn));
            Assert.Null(store.Current);
            Assert.Null(store.Peek("2026-autumn"));
            Assert.Null(store.Peek(null));
        }

        [Fact]
        public async Task Current_IsAlsoServedByKeyWithoutAnotherFetch()
        {
            var store = NewStore();
            await store.GetCurrentAsync(Returns(Ids(1), Ids(10)), Autumn);
            int calls = 0;

            var result = await store.GetAsync(2026, AnimeSeason.Autumn, Returns(Ids(2), Ids(20), () => calls++), Autumn.AddHours(1));

            Assert.Equal(0, calls);
            Assert.Equal(Ids(10), result.Season.Characters);
        }

        [Fact]
        public async Task Season_IsFetchedOnceAndKeptForADay()
        {
            var store = NewStore();
            int calls = 0;

            var first = await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5), Ids(50), () => calls++), Autumn);
            var again = await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5), Ids(51), () => calls++), Autumn.AddHours(23));

            Assert.Equal(1, calls);
            Assert.Null(first.Error);
            Assert.Equal("2026-summer", first.Season.Key);
            Assert.Same(first.Season, again.Season);
            Assert.Null(store.Current);
        }

        [Fact]
        public async Task Season_AfterADay_IsReplacedNotMerged()
        {
            var store = NewStore();
            await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5, 6), Ids(50, 60)), Autumn);

            var result = await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5), Ids(50, 70)), Autumn.Add(Day));

            Assert.Equal(Ids(5), result.Season.Titles);
            Assert.Equal(Ids(50, 70), result.Season.Characters);
        }

        [Fact]
        public async Task Season_Force_ReplacesFreshCopy()
        {
            var store = NewStore();
            await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5), Ids(50)), Autumn);

            var result = await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5), Ids(51)), Autumn.AddMinutes(1), force: true);

            Assert.Equal(Ids(51), result.Season.Characters);
            Assert.Equal(Ids(51), store.Peek("2026-summer").Characters);
        }

        [Fact]
        public async Task Season_FailedRefresh_KeepsOlderCopyAndTellsWhy()
        {
            var store = NewStore();
            await store.GetAsync(2026, AnimeSeason.Summer, Returns(Ids(5), Ids(50)), Autumn);

            var forced = await store.GetAsync(2026, AnimeSeason.Summer, Throws(), Autumn.AddMinutes(1), force: true);
            Assert.Equal(Ids(50), forced.Season.Characters);
            Assert.Equal("NotFound", forced.Error);
            Assert.False(forced.NotFound);

            var stale = await store.GetAsync(2026, AnimeSeason.Summer, Throws(), Autumn.Add(Day));
            Assert.Equal(Ids(50), stale.Season.Characters);
            Assert.Equal("NotFound", stale.Error);
        }

        [Fact]
        public async Task Season_ShindenDoesNotHave_IsNotFoundAndNotAskedAgainRightAway()
        {
            var store = NewStore();
            int calls = 0;

            var result = await store.GetAsync(2019, AnimeSeason.Winter, Returns(Ids(), Ids(), () => calls++), Autumn);
            Assert.True(result.NotFound);
            Assert.Null(result.Season);

            Assert.True((await store.GetAsync(2019, AnimeSeason.Winter, Returns(Ids(), Ids(), () => calls++), Autumn.AddMinutes(4))).NotFound);
            Assert.Equal(1, calls);

            await store.GetAsync(2019, AnimeSeason.Winter, Returns(Ids(), Ids(), () => calls++), Autumn.Add(Retry));
            Assert.Equal(2, calls);
            Assert.Empty(store.All());
        }

        [Fact]
        public async Task Season_ShindenDown_IsNotMistakenForMissingSeason()
        {
            var store = NewStore();

            var result = await store.GetAsync(2026, AnimeSeason.Summer, Throws(), Autumn);
            var waiting = await store.GetAsync(2026, AnimeSeason.Summer, Throws(), Autumn.AddMinutes(1));

            Assert.Null(result.Season);
            Assert.False(result.NotFound);
            Assert.Equal("NotFound", waiting.Error);
            Assert.False(waiting.NotFound);
        }

        [Fact]
        public async Task All_ListsNewestSeasonFirst()
        {
            var store = NewStore();
            await store.GetCurrentAsync(Returns(Ids(7), Ids(20)), Winter);
            await store.GetAsync(2026, AnimeSeason.Autumn, Returns(Ids(1), Ids(10)), Winter);

            Assert.Equal(new[] { "2027-winter", "2026-autumn" }, store.All().Select(x => x.Key));
            Assert.Equal("2027-winter", store.Current.Key);
            Assert.Null(store.FailedAt);
        }
    }

    public class SeasonPackTests
    {
        private class ShindenStub : HttpMessageHandler
        {
            public List<Uri> Requests { get; } = new List<Uri>();
            public string Season { get; set; } = @"{ ""titles"": [ 100 ], ""characters"": [ ""15"" ] }";
            public Dictionary<string, string> Seasons { get; } = new Dictionary<string, string>();
            public string AnimePool { get; set; }
            public int MissingCharacters { get; set; }
            public bool Down { get; set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri.AbsolutePath;
                lock (Requests) Requests.Add(request.RequestUri);

                string json = null;
                if (path == "/compat/php-api/anime/current-season")
                {
                    var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                    var key = query["year"] == null ? null : $"{query["year"]}-{query["season"]}";
                    json = key != null && Seasons.TryGetValue(key, out var season) ? season : Season;
                }
                if (path == "/compat/php-api/character/flat-list-anime")
                    json = AnimePool;
                if (path.StartsWith("/compat/php-api/character/") && !path.Contains("flat-list") && MissingCharacters-- <= 0)
                {
                    var id = path.Split('/').Last();
                    json = $@"{{ ""character_id"": ""{id}"", ""first_name"": ""Postać"", ""last_name"": ""{id}"", ""picture_artifact_id"": null }}";
                }

                if (Down)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

                return Task.FromResult(json == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
        }

        private readonly ShindenStub _stub = new ShindenStub();
        private readonly FixedTime _time = new FixedTime { Value = new DateTime(2026, 11, 7, 12, 0, 0) };
        private readonly Sanakan.Services.Shinden _shinden;
        private readonly Waifu _waifu;

        public SeasonPackTests()
        {
            var client = Sanakan.ShindenCompat.ShindenClient.Create(new ConfigShinden { Token = "token", UserAgent = "tests", Marmolade = "marmolade" },
                null, _stub, TimeSpan.FromSeconds(5));
            var logger = new ListLogger();
            _shinden = new Sanakan.Services.Shinden(client, null, null, logger, _time);
            _waifu = new Waifu(null, client, null, logger, null, null, null, _time, _shinden, null, new FakeConfig());
        }

        private static BoosterPack SeasonPack(string season, int cards = 2) => new BoosterPack
        {
            CardCnt = cards,
            Season = season,
            CardSourceFromPack = CardSource.Lottery,
            MinRarity = Rarity.E,
        };

        private int SeasonRequests => _stub.Requests.Count(x => x.AbsolutePath.EndsWith("current-season"));

        private int CharacterRequests => _stub.Requests.Count(x => x.AbsolutePath.StartsWith("/compat/php-api/character/") && !x.AbsolutePath.Contains("flat-list"));

        [Fact]
        public async Task SeasonPack_DrawsOnlyFromCharactersOfItsSeason()
        {
            _stub.Season = @"{ ""titles"": [ 100, 101 ], ""characters"": [ ""15"", ""16"" ] }";
            var season = await _shinden.GetCurrentSeasonAsync();

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack(season.Key, 10), CharacterPoolType.Anime);

            Assert.Equal(10, cards.Count);
            Assert.All(cards, x => Assert.Contains(x.Character, new ulong[] { 15, 16 }));
            Assert.All(cards, x => Assert.Equal(CardSource.Lottery, x.Source));
            Assert.Equal(1, SeasonRequests);
        }

        [Fact]
        public async Task SeasonPack_CharactersInAnimePool_AreNotAskedForOneByOne()
        {
            _stub.Season = @"{ ""titles"": [ 100 ], ""characters"": [ ""15"", ""16"" ] }";
            _stub.AnimePool = @"[ { ""c"": 15, ""p"": 1234, ""f"": ""Lelouch"", ""l"": ""Lamperouge"", ""t"": ""Code Geass"", ""n"": 1 },
                { ""c"": 16, ""p"": 0, ""f"": ""C.C."", ""l"": """", ""t"": ""Code Geass"", ""n"": 2 } ]";
            var season = await _shinden.GetCurrentSeasonAsync();

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack(season.Key, 6), CharacterPoolType.Anime);

            Assert.Equal(6, cards.Count);
            Assert.Equal(0, CharacterRequests);
            Assert.All(cards, x => Assert.Equal("Code Geass", x.Title));
            Assert.All(cards.Where(x => x.Character == 15), x => Assert.Equal("Lelouch Lamperouge", x.Name));
            Assert.All(cards.Where(x => x.Character == 15), x => Assert.False(string.IsNullOrEmpty(x.Image)));
        }

        [Fact]
        public async Task SeasonPack_CharacterMissingFromPool_IsAskedForOnShinden()
        {
            _stub.Season = @"{ ""titles"": [ 100 ], ""characters"": [ ""17"" ] }";
            _stub.AnimePool = @"[ { ""c"": 15, ""p"": 1234, ""f"": ""Lelouch"", ""l"": ""Lamperouge"", ""t"": ""Code Geass"", ""n"": 1 } ]";
            var season = await _shinden.GetCurrentSeasonAsync();

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack(season.Key, 1), CharacterPoolType.Anime);

            Assert.Equal(17ul, Assert.Single(cards).Character);
            Assert.Equal(1, CharacterRequests);
        }

        [Fact]
        public async Task OldSeasonPack_DrawsFromThatSeasonAndNotTheCurrentOne()
        {
            _stub.Seasons["2026-summer"] = @"{ ""titles"": [ 50 ], ""characters"": [ ""77"" ] }";
            await _shinden.GetCurrentSeasonAsync();

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack("2026-summer"), CharacterPoolType.Anime);

            Assert.Equal(2, cards.Count);
            Assert.All(cards, x => Assert.Equal(77ul, x.Character));
            Assert.Contains(_stub.Requests, x => x.Query.Contains("year=2026") && x.Query.Contains("season=summer"));
        }

        [Fact]
        public async Task SeasonPack_OfSeasonShindenDoesNotHave_FallsBackToCurrentSeason()
        {
            _stub.Seasons["2020-spring"] = @"{ ""titles"": [], ""characters"": [] }";

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack("2020-spring"), CharacterPoolType.Anime);

            Assert.Equal(2, cards.Count);
            Assert.All(cards, x => Assert.Equal(15ul, x.Character));
        }

        [Fact]
        public async Task SeasonPack_WhileShindenIsDown_StaysUnopenedInsteadOfUsingAnotherSeason()
        {
            await _shinden.GetCurrentSeasonAsync();
            _stub.Down = true;

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack("2026-summer"), CharacterPoolType.Anime);

            Assert.Empty(cards);
        }

        [Fact]
        public async Task SeasonPack_MissingCharacter_IsReplacedByAnotherDraw()
        {
            await _shinden.GetCurrentSeasonAsync();
            _stub.MissingCharacters = 2;

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack(_shinden.Seasons.Current.Key, 1), CharacterPoolType.Anime);

            Assert.Single(cards);
            Assert.Equal(15ul, cards[0].Character);
            Assert.Equal(3, CharacterRequests);
        }

        [Fact]
        public async Task SeasonPack_OnlyMissingCharacters_StopsAfterThreeDrawsPerCard()
        {
            await _shinden.GetCurrentSeasonAsync();
            _stub.MissingCharacters = int.MaxValue;

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack(_shinden.Seasons.Current.Key, 1), CharacterPoolType.Anime);

            Assert.Empty(cards);
            Assert.Equal(3, CharacterRequests);
        }

        [Fact]
        public async Task Season_UntaggedResponse_IsKeptAsRequestedSeason()
        {
            _stub.Season = @"{ ""titles"": [ 300 ], ""characters"": [ ""30"" ] }";

            var result = await _shinden.GetSeasonAsync("2026-summer");

            Assert.Null(result.Error);
            Assert.Equal("2026-summer", result.Season.Key);
            Assert.Null(_shinden.Seasons.Current);
        }

        [Fact]
        public async Task Season_OtherSeasonReturned_IsRejected()
        {
            _stub.Season = @"{ ""season"": { ""year"": 2026, ""season"": ""spring"" }, ""titles"": [ 300 ], ""characters"": [ ""30"" ] }";

            var result = await _shinden.GetSeasonAsync("2026-summer");

            Assert.Null(result.Season);
            Assert.False(result.NotFound);
            Assert.Contains("2026-spring", result.Error);
            Assert.Empty(_shinden.Seasons.All());
        }

        [Fact]
        public async Task Season_InvalidKey_IsNotFoundWithoutAskingShinden()
        {
            Assert.True((await _shinden.GetSeasonAsync("2026-monsoon")).NotFound);
            Assert.Empty(_stub.Requests);
        }

        [Fact]
        public async Task Season_Force_AsksShindenAgain()
        {
            _stub.Seasons["2026-summer"] = @"{ ""titles"": [ 50 ], ""characters"": [ ""77"" ] }";
            await _shinden.GetSeasonAsync("2026-summer");
            _stub.Seasons["2026-summer"] = @"{ ""titles"": [ 50 ], ""characters"": [ ""78"" ] }";

            Assert.Equal(new ulong[] { 77 }, (await _shinden.GetSeasonAsync("2026-summer")).Season.Characters);
            Assert.Equal(new ulong[] { 78 }, (await _shinden.GetSeasonAsync("2026-summer", force: true)).Season.Characters);
            Assert.Equal(2, SeasonRequests);
        }

        [Fact]
        public async Task CurrentSeason_TaggedByShinden_UsesTagInsteadOfCalendar()
        {
            _stub.Season = @"{ ""season"": { ""year"": 2026, ""season"": ""summer"" }, ""titles"": [ 100 ], ""characters"": [ ""15"" ] }";

            Assert.Equal("2026-summer", (await _shinden.GetCurrentSeasonAsync()).Key);
        }

        [Fact]
        public async Task SeasonPack_WithoutAnySeason_GivesNoCardsSoItIsNotConsumed()
        {
            _stub.Season = @"{ ""titles"": [], ""characters"": [] }";

            var cards = await _waifu.OpenBoosterPackAsync(null, SeasonPack("2026-autumn"), CharacterPoolType.Anime);

            Assert.Empty(cards);
        }
    }
}
