#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sanakan.Api.Models;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.Time;

namespace Sanakan.Api
{
    // Wishlist changes made the way the bot's żdodaj, żdodajs and żusuń commands make them, for the player and the site.
    public class WishlistEditor
    {
        public const int MaxAddsPerRequest = 50;
        public const int MaxRemovalsPerRequest = 1000;
        public const string NotOnShindenCode = "not_on_shinden";

        private readonly ISystemTime _time;
        private readonly Services.Shinden _shinden;

        public WishlistEditor(ISystemTime time, Services.Shinden shinden)
        {
            _time = time;
            _shinden = shinden;
        }

        // Shinden is asked before the change is queued, so a slow Shinden does not hold the player's queue
        public async Task<(IActionResult Error, Dictionary<ulong, string> Names)> PrepareAddAsync(WishlistChange change, HttpResponse response)
        {
            if (change == null || (change.Type != WishlistObjectType.Title && change.Type != WishlistObjectType.Character))
                return ("Only titles and characters can be added!".ToResponse(400), null);

            var invalid = ValidateIds(change.Ids, MaxAddsPerRequest);
            if (invalid != null) return (invalid, null);

            var ids = change.Ids.Distinct().ToList();
            var lookups = await BoundedParallel.SelectAsync(ids, BoundedParallel.ShindenLookups, id => GetNameAsync(change.Type, id));
            var notFound = ids.Zip(lookups).Where(x => x.Second.Name == null && x.Second.NotFound).Select(x => x.First).ToList();
            if (notFound.Count > 0)
                return (ApiResponses.WithCode(404, NotOnShindenCode, "Not found on shinden!", new { ids = notFound }), null);

            if (lookups.Any(x => x.Name == null))
                return (ApiResponses.ShindenUnavailable(response), null);

            return (null, ids.Zip(lookups).ToDictionary(x => x.First, x => x.Second.Name));
        }

        public static IActionResult ValidateRemove(WishlistChange change)
        {
            if (change == null || !Enum.IsDefined(change.Type))
                return "Unknown wishlist entry type!".ToResponse(400);

            return ValidateIds(change.Ids, MaxRemovalsPerRequest);
        }

        public async Task<IActionResult> AddAsync(Database.DatabaseContext db, ulong discordId, WishlistChange change, Dictionary<ulong, string> names, string nick)
        {
            var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
            var deck = buser.GameDeck;
            var ids = names.Keys.ToList();
            var already = ids.Where(id => deck.Wishes.Any(x => x.Type == change.Type && x.ObjectId == id)).ToList();
            var added = new List<WishlistObject>();
            foreach (var id in ids.Except(already))
            {
                var wish = new WishlistObject
                {
                    Type = change.Type,
                    ObjectId = id,
                    ObjectName = names[id],
                    Entry = change.Persistent ? WishlistEntryType.Persistent : WishlistEntryType.Normal,
                };

                if (!deck.WishlistIsPrivate)
                {
                    if (wish.AffectsWishlistCount())
                        await db.CreateOrChangeWishlistCountByAsync(wish.ObjectId, wish.ObjectName);

                    var isTitle = wish.Type == WishlistObjectType.Title;
                    await db.UserActivities.AddAsync(new UserActivityBuilder(_time).AddMisc(isTitle ? $"t:{wish.ObjectName}" : $"c:{wish.ObjectName.Trim()}")
                        .WithUser(buser, nick ?? "")
                        .WithType(isTitle ? ActivityType.AddedToWishlistTitle : ActivityType.AddedToWishlistCharacter, wish.ObjectId).Build());
                }

                deck.Wishes.Add(wish);
                added.Add(wish);
            }

            if (added.Count > 0)
            {
                buser.MarkActivity(_time.Now());
                await db.SaveChangesAsync();
            }

            return new OkObjectResult(new WishlistAddResult { Added = added.Select(UserWishlistEntry.From).ToList(), AlreadyOnList = already });
        }

        public async Task<IActionResult> RemoveAsync(Database.DatabaseContext db, ulong discordId, WishlistChange change)
        {
            var ids = change.Ids.Distinct().ToList();
            var buser = await db.GetUserOrCreateSimpleAsync(discordId, _time);
            var deck = buser.GameDeck;
            var wishes = deck.Wishes.Where(x => x.Type == change.Type && ids.Contains(x.ObjectId)).ToList();
            foreach (var wish in wishes)
            {
                if (wish.AffectsWishlistCount() && !deck.WishlistIsPrivate)
                    await db.CreateOrChangeWishlistCountByAsync(wish.ObjectId, wish.ObjectName, -1, -1);

                deck.Wishes.Remove(wish);
            }

            if (wishes.Count > 0)
                await db.SaveChangesAsync();

            var removed = wishes.Select(x => x.ObjectId).Distinct().ToList();
            return new OkObjectResult(new WishlistRemoveResult { Removed = removed, NotOnList = ids.Except(removed).ToList() });
        }

        private async Task<(string Name, bool NotFound)> GetNameAsync(WishlistObjectType type, ulong id)
        {
            if (type == WishlistObjectType.Title)
            {
                var (title, titleNotFound) = await _shinden.GetInfoFromTitleWithStatusAsync(id);
                return (title?.Title, titleNotFound);
            }

            var (character, notFound) = await _shinden.GetCharacterInfoWithStatusAsync(id);
            return (character?.ToString(), notFound);
        }

        private static IActionResult ValidateIds(List<ulong> ids, int max)
        {
            if (ids == null || ids.Count < 1)
                return "No ids provided!".ToResponse(400);

            if (ids.Count > max)
                return $"Too many ids (max {max})!".ToResponse(400);

            return null;
        }
    }
}
