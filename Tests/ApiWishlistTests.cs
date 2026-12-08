using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Sanakan.Api;
using Sanakan.Api.Controllers;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Sanakan.Database.Models.Analytics;
using Sanakan.Extensions;
using Sanakan.ShindenCompat;
using Sanakan.ShindenCompat.Models.Entities;
using Xunit;

namespace Artifacts
{
    // the player's wishlist changes through the API follow the bot's żdodaj, żdodajs and żusuń commands
    public class ApiWishlistTests : IDisposable
    {
        private const ulong Player = 10;
        private const ulong First = CustomCharacters.IdStart + 1;
        private const ulong Second = CustomCharacters.IdStart + 2;
        private const ulong Title = 40;
        private const ulong PlayerOnShinden = 777;

        private readonly WaifuCommandHarness _h = new WaifuCommandHarness();
        private readonly FakeExecutor _executor = new FakeExecutor { RunImmediately = true };

        public ApiWishlistTests()
        {
            _h.Shinden.CustomCharacterInfo = id => Task.FromResult<Sanakan.ShindenCompat.Models.ICharacterInfo>(Character(id));
            _h.TitleInfos[Title] = new JObject
            {
                ["title_id"] = Title.ToString(), ["type"] = "Anime", ["title"] = "Seria", ["anime"] = new JObject { ["anime_type"] = "TV" }, ["tags"] = new JArray(),
            };
        }

        public void Dispose() => _h.Dispose();

        private static CharacterInfo Character(ulong id) => new CharacterInfo { Id = id, FirstName = "Postać", LastName = $"{id % 1000}" };

        private async Task SeedAsync(bool privateWishlist = false, bool blacklisted = false)
        {
            using var db = await _h.CreateAsync();
            var user = new User().Default(Player, _h.Time.Now());
            user.Shinden = PlayerOnShinden;
            user.IsBlacklisted = blacklisted;
            user.GameDeck.WishlistIsPrivate = privateWishlist;
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        private PlayerController Controller(ulong player = Player)
        {
            var controller = new PlayerController(_h.Config, _h.Time, _executor, _h.Tags, null, null, _h.Shinden);
            ControllerHarness.Attach(controller);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("DiscordId", player.ToString()) }, "test"));
            return controller;
        }

        private WaifuController Site()
        {
            var controller = new WaifuController(null, null, _executor, _h.Tags, _h.Config, _h.Time, _h.Shinden, null, null, null);
            ControllerHarness.Attach(controller);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Webpage, "site") }, "test"));
            return controller;
        }

        private static WishlistChange Change(WishlistObjectType type, params ulong[] ids) => new WishlistChange { Type = type, Ids = ids.ToList() };

        private List<WishlistObject> Wishes()
        {
            using var db = _h.Open();
            return db.Wishes.AsNoTracking().Where(x => x.GameDeckId == Player).AsEnumerable().OrderBy(x => x.ObjectId).ToList();
        }

        private WishlistCount CountOf(ulong id)
        {
            using var db = _h.Open();
            return db.WishlistCountData.AsNoTracking().FirstOrDefault(x => x.Id == id);
        }

        private List<UserActivity> Activities()
        {
            using var db = _h.Open();
            return db.UserActivities.AsNoTracking().Where(x => x.UserId == Player).ToList();
        }

        [Fact]
        public async Task Adding_StoresNamesCountsAndActivity_AndSkipsWhatIsAlreadyThere()
        {
            await SeedAsync();

            var result = await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, First, Second, First));
            var added = Assert.IsType<WishlistAddResult>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(new[] { (First, Character(First).ToString(), false), (Second, Character(Second).ToString(), false) },
                added.Added.Select(x => (x.ObjectId, x.Name, x.Persistent)));
            Assert.Empty(added.AlreadyOnList);

            var title = await Controller().AddToWishlistAsync(new WishlistChange { Type = WishlistObjectType.Title, Ids = new List<ulong> { Title }, Persistent = true });
            var addedTitle = Assert.Single(((WishlistAddResult)((OkObjectResult)title).Value).Added);
            Assert.Equal((Title, "Seria", true), (addedTitle.ObjectId, addedTitle.Name, addedTitle.Persistent));

            var wishes = Wishes();
            Assert.Equal(3, wishes.Count);
            Assert.Equal(WishlistEntryType.Persistent, wishes.Single(x => x.Type == WishlistObjectType.Title).Entry);
            Assert.All(wishes.Where(x => x.Type == WishlistObjectType.Character), x => Assert.Equal(WishlistEntryType.Normal, x.Entry));

            // only characters are counted, like in the bot
            Assert.Equal((1, 1), (CountOf(First).Count, CountOf(First).ACount));
            Assert.Equal(1, CountOf(Second).Count);
            Assert.Null(CountOf(Title));

            var activities = Activities();
            Assert.Equal(2, activities.Count(x => x.Type == ActivityType.AddedToWishlistCharacter));
            Assert.Equal(Title, activities.Single(x => x.Type == ActivityType.AddedToWishlistTitle).TargetId);

            // a repeated request changes nothing
            var again = (WishlistAddResult)((OkObjectResult)await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, First, Second))).Value;
            Assert.Empty(again.Added);
            Assert.Equal(new[] { First, Second }, again.AlreadyOnList);
            Assert.Equal(3, Wishes().Count);
            Assert.Equal(1, CountOf(First).Count);
            Assert.Equal(3, Activities().Count);
        }

        [Fact]
        public async Task Adding_ToAPrivateWishlist_CountsNothingAndLeavesNoActivity()
        {
            await SeedAsync(privateWishlist: true);

            Assert.Equal(200, (await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, First))).StatusOf());

            Assert.Single(Wishes());
            Assert.Null(CountOf(First));
            Assert.Empty(Activities());
        }

        [Fact]
        public async Task Adding_WhatShindenDoesNotKnowOrDoesNotAnswer_AddsNothing()
        {
            await SeedAsync();
            const ulong unknownCharacter = 5;
            const ulong failingTitle = 41;
            _h.FailingTitleInfos.Add(failingTitle);

            var missing = await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, First, unknownCharacter));
            Assert.Equal(404, missing.StatusOf());
            var body = JObject.FromObject(((ObjectResult)missing).Value);
            Assert.Equal(WishlistEditor.NotOnShindenCode, (string)body["code"]);
            Assert.Equal(new[] { unknownCharacter }, body["details"]["ids"].ToObject<ulong[]>());

            var controller = Controller();
            Assert.Equal(503, (await controller.AddToWishlistAsync(Change(WishlistObjectType.Title, Title, failingTitle))).StatusOf());
            Assert.True(controller.Response.Headers.ContainsKey(ApiResponses.RetryAfterHeader));

            Assert.Empty(Wishes());
            Assert.Null(CountOf(First));
            Assert.Empty(Activities());
        }

        [Fact]
        public async Task Adding_RejectsCardsAndBadIdLists()
        {
            await SeedAsync();
            var tooMany = Enumerable.Range(1, WishlistEditor.MaxAddsPerRequest + 1).Select(x => (ulong)x).ToArray();

            Assert.Equal(400, (await Controller().AddToWishlistAsync(Change(WishlistObjectType.Card, 1))).StatusOf());
            Assert.Equal(400, (await Controller().AddToWishlistAsync(Change((WishlistObjectType)7, First))).StatusOf());
            Assert.Equal(400, (await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character))).StatusOf());
            Assert.Equal(400, (await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, tooMany))).StatusOf());
            Assert.Equal(400, (await Controller().AddToWishlistAsync(null)).StatusOf());
            Assert.Empty(Wishes());
        }

        [Fact]
        public async Task Removing_DropsTheEntriesAndLowersTheCounts()
        {
            await SeedAsync();
            await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, First, Second));
            await Controller().AddToWishlistAsync(Change(WishlistObjectType.Title, Title));
            using (var db = _h.Open())
            {
                db.Wishes.Add(new WishlistObject { GameDeckId = Player, Type = WishlistObjectType.Card, ObjectId = 900, ObjectName = "karta" });
                await db.SaveChangesAsync();
            }

            var result = await Controller().RemoveFromWishlistAsync(Change(WishlistObjectType.Character, First, Title, First));
            var removed = Assert.IsType<WishlistRemoveResult>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(new[] { First }, removed.Removed);
            Assert.Equal(new[] { Title }, removed.NotOnList);
            Assert.Equal((0, 0), (CountOf(First).Count, CountOf(First).ACount));
            Assert.Equal(1, CountOf(Second).Count);

            Assert.Equal(200, (await Controller().RemoveFromWishlistAsync(Change(WishlistObjectType.Card, 900))).StatusOf());
            Assert.Equal(200, (await Controller().RemoveFromWishlistAsync(Change(WishlistObjectType.Title, Title))).StatusOf());
            Assert.Equal(new[] { Second }, Wishes().Select(x => x.ObjectId));

            var nothing = (WishlistRemoveResult)((OkObjectResult)await Controller().RemoveFromWishlistAsync(Change(WishlistObjectType.Character, First))).Value;
            Assert.Empty(nothing.Removed);
            Assert.Equal(0, CountOf(First).Count);
        }

        [Fact]
        public async Task Removing_RejectsBadRequests_AndChangesOfAMissingPlayerAnswer404()
        {
            await SeedAsync();
            var tooMany = Enumerable.Range(1, WishlistEditor.MaxRemovalsPerRequest + 1).Select(x => (ulong)x).ToArray();

            Assert.Equal(400, (await Controller().RemoveFromWishlistAsync(Change((WishlistObjectType)7, 1))).StatusOf());
            Assert.Equal(400, (await Controller().RemoveFromWishlistAsync(null)).StatusOf());
            Assert.Equal(400, (await Controller().RemoveFromWishlistAsync(Change(WishlistObjectType.Character))).StatusOf());
            Assert.Equal(400, (await Controller().RemoveFromWishlistAsync(new WishlistChange { Type = WishlistObjectType.Character })).StatusOf());
            Assert.Equal(400, (await Controller().RemoveFromWishlistAsync(Change(WishlistObjectType.Character, tooMany))).StatusOf());

            Assert.Equal(404, (await Controller(12345).RemoveFromWishlistAsync(Change(WishlistObjectType.Character, First))).StatusOf());
            Assert.Equal(404, (await Controller(12345).AddToWishlistAsync(Change(WishlistObjectType.Character, First))).StatusOf());
        }

        [Fact]
        public async Task Site_ChangesTheWishlistByShindenId_LikeThePlayer()
        {
            await SeedAsync();

            var result = await Site().AddToShindenUserWishlistAsync(PlayerOnShinden,
                new WishlistChange { Type = WishlistObjectType.Character, Ids = new List<ulong> { First, Second }, Persistent = true });
            var added = Assert.IsType<WishlistAddResult>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(new[] { First, Second }, added.Added.Select(x => x.ObjectId));
            Assert.All(Wishes(), x => Assert.Equal(WishlistEntryType.Persistent, x.Entry));
            Assert.Equal(1, CountOf(First).Count);
            Assert.Equal(2, Activities().Count(x => x.Type == ActivityType.AddedToWishlistCharacter));

            // what the site added, the player sees and can change
            var again = (WishlistAddResult)((OkObjectResult)await Controller().AddToWishlistAsync(Change(WishlistObjectType.Character, First))).Value;
            Assert.Equal(new[] { First }, again.AlreadyOnList);

            var removed = (WishlistRemoveResult)((OkObjectResult)await Site().RemoveFromShindenUserWishlistAsync(PlayerOnShinden,
                Change(WishlistObjectType.Character, First, Title))).Value;
            Assert.Equal(new[] { First }, removed.Removed);
            Assert.Equal(new[] { Title }, removed.NotOnList);
            Assert.Equal(new[] { Second }, Wishes().Select(x => x.ObjectId));
            Assert.Equal(0, CountOf(First).Count);

            Assert.Equal(404, (await Site().AddToShindenUserWishlistAsync(PlayerOnShinden, Change(WishlistObjectType.Character, 5))).StatusOf());
            Assert.Equal(400, (await Site().AddToShindenUserWishlistAsync(PlayerOnShinden, Change(WishlistObjectType.Card, 1))).StatusOf());
            Assert.Equal(400, (await Site().RemoveFromShindenUserWishlistAsync(PlayerOnShinden, null)).StatusOf());
        }

        [Fact]
        public async Task Site_ReadsTheEntriesOfAPrivateWishlist()
        {
            await SeedAsync(privateWishlist: true);
            await Site().AddToShindenUserWishlistAsync(PlayerOnShinden, Change(WishlistObjectType.Character, First));
            await Site().AddToShindenUserWishlistAsync(PlayerOnShinden, Change(WishlistObjectType.Title, Title));

            var wishlist = Assert.IsType<UserWishlist>(Assert.IsType<OkObjectResult>(await Site().GetShindenUserWishlistEntriesAsync(PlayerOnShinden)).Value);
            Assert.True(wishlist.IsPrivate);
            Assert.Equal(new[] { (WishlistObjectType.Character, First, Character(First).ToString()), (WishlistObjectType.Title, Title, "Seria") },
                wishlist.Entries.OrderBy(x => x.Type).Reverse().Select(x => (x.Type, x.ObjectId, x.Name)));

            // the public raw list stays hidden
            Assert.Equal(403, (await Site().GetUsersRawWishlistByShindenIdAsync(PlayerOnShinden)).Result.StatusOf());
            Assert.Equal(404, (await Site().GetShindenUserWishlistEntriesAsync(PlayerOnShinden + 1)).StatusOf());
        }

        [Fact]
        public async Task Site_AnswersForAnUnknownOrBlacklistedPlayerWithoutChangingAnything()
        {
            await SeedAsync(blacklisted: true);
            Assert.Equal(403, (await Site().GetShindenUserWishlistEntriesAsync(PlayerOnShinden)).StatusOf());

            Assert.Equal(403, (await Site().AddToShindenUserWishlistAsync(PlayerOnShinden, Change(WishlistObjectType.Character, First))).StatusOf());
            Assert.Equal(403, (await Site().RemoveFromShindenUserWishlistAsync(PlayerOnShinden, Change(WishlistObjectType.Character, First))).StatusOf());
            Assert.Equal(404, (await Site().AddToShindenUserWishlistAsync(PlayerOnShinden + 1, Change(WishlistObjectType.Character, First))).StatusOf());
            Assert.Equal(404, (await Site().RemoveFromShindenUserWishlistAsync(0, Change(WishlistObjectType.Character, First))).StatusOf());

            Assert.Empty(Wishes());
            Assert.Empty(_executor.Added);
        }
    }
}
