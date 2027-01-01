#pragma warning disable 1591
#pragma warning disable 0169

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Executor;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat;

namespace Sanakan.Services
{
    public enum TopType
    {
        Level, ScCnt, TcCnt, Posts, PostsMonthly, PostsMonthlyCharacter, Commands, Cards, CardsPower, Card, Karma, KarmaNegative, Pvp, PvpSeason, PcCnt, AcCnt
    }

    public sealed record TopEntry(ulong UserId, string Value);

    public enum FColor : uint
    {
        None = 0x000000,
        CleanColor = 0x111111,

        Violet = 0xFF2BDF,
        LightPink = 0xDBB0EF,
        Pink = 0xFF0090,
        Green = 0x33CC66,
        LightGreen = 0x93F600,
        LightOrange = 0xFFC125,
        Orange = 0xFF731C,
        DarkGreen = 0x808000,
        LightYellow = 0xE2E1A3,
        Yellow = 0xFDE456,
        Grey = 0x828282,
        LightBlue = 0x7FFFD4,
        Purple = 0x9A49EE,
        Brown = 0xA85100,
        Red = 0xF31400,
        AgainBlue = 0x11FAFF,
        AgainPinkish = 0xFF8C8C,
        DefinitelyNotWhite = 0xFFFFFE,

        GrassGreen = 0x66FF66,
        SeaTurquoise = 0x33CCCC,
        Beige = 0xA68064,
        Pistachio = 0x8FBC8F,
        DarkSkyBlue = 0x5959AB,
        Lilac = 0xCCCCFF,
        SkyBlue = 0x99CCFF,

        NeonPink = 0xE1137A,
        ApplePink = 0xFF0033,
        RosePink = 0xFF3366,
        LightLilac = 0xFF99CC,
        PowderPink = 0xFF66CC,
        CherryPurple = 0xCC0099,
        BalloonPurple = 0xBE4DCC,
        SoftPurple = 0xE37EEB,
        CleanSkyBlue = 0x6666FF,
        WeirdGreen = 0x97F5AE,
        DirtyGreen = 0x739546,
        LightBeige = 0xCCCC66,
        TrueYellow = 0xFFFF00,
        OrangeFox = 0xFF9900,
        Salmon = 0xFF8049,
        BearBrown = 0xCC3300,
        DarkRose = 0x993333,
        LightRose = 0xAD4A4A,
        DarkBeige = 0x996633,
        SkinColor = 0xFFC18A,
        DirtyLilac = 0x996666,
        Silver = 0xC0C0C0,

        Ejzur = 0x007FFF,
        BlueBlueBlue = 0x1F75FE,
    }


    public class Profile
    {
        private DiscordSocketClient _client;
        private ShindenClient _shClient;
        private ImageProcessing _img;
        private ISystemTime _time;
        private ILogger _logger;
        private IConfig _config;
        private IExecutor _exe;
        private Timer _timer;

        public string GetRainbowColorNameStart() => "$RCS#";

        public Profile(DiscordSocketClient client, ShindenClient shClient, ImageProcessing img,
            ILogger logger, IConfig config, ISystemTime time, IExecutor exe)
        {
            _shClient = shClient;
            _client = client;
            _logger = logger;
            _config = config;
            _time = time;
            _exe = exe;
            _img = img;

            if (BuildInfo.IsDebug)
                return;

            _timer = new Timer(async _ =>
            {
                try
                {
                    await CyclicCheckAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Profile: check: {ex}");
                }
            },
            null,
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(10));
        }

        private async Task CyclicCheckAsync()
        {
            using (var db = new Database.DatabaseContext(_config))
            {
                if (!db.TimeStatuses.AsQueryable().AsNoTracking()
                    .Any(x => (x.Type == StatusType.Color || x.Type == StatusType.Globals || x.Type == StatusType.RainbowColor) && x.BValue))
                {
                    return;
                }
            }

            var task = new Executable($"subs check", new Func<Task>(async () =>
            {
                using (var db = new Database.DatabaseContext(_config))
                {
                    bool save = false;
                    var subs = await db.TimeStatuses.AsQueryable().Where(x => (x.Type == StatusType.Color || x.Type == StatusType.Globals || x.Type == StatusType.RainbowColor) && x.BValue).ToListAsync();
                    foreach (var sub in subs)
                    {
                        if (sub.IsActive(_time.Now()))
                            continue;

                        var guild = _client.GetGuild(sub.Guild);
                        if (guild != null)
                        {
                            try
                            {
                                switch (sub.Type)
                                {
                                    case StatusType.Globals:
                                        var guildConfig = await db.GetCachedGuildFullConfigAsync(sub.Guild);
                                        await RemoveRoleAsync(guild, guildConfig?.GlobalEmotesRole ?? 0, sub.UserId);
                                        break;

                                    case StatusType.Color:
                                        await RomoveUserColorAsync(guild.GetUser(sub.UserId));
                                        break;

                                    case StatusType.RainbowColor:
                                        await RemoveUserRainbowColorAsync(guild.GetUser(sub.UserId), GetRainbowColorNameStart());
                                        break;

                                    default:
                                        break;
                                }
                            }
                            catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMember)
                            {
                                // stale member cache - the user is no longer in the guild
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError($"Profile: subs check {sub.Id}: {ex}");
                                continue;
                            }
                        }

                        save = true;
                        sub.BValue = false;
                    }

                    if (save)
                        await db.SaveChangesAsync();
                }
            }), reason: "auto:subskrypcje");

            await _exe.TryAdd(task, TimeSpan.FromSeconds(1));
        }

        private async Task RemoveRoleAsync(SocketGuild guild, ulong roleId, ulong userId)
        {
            var role = guild.GetRole(roleId);
            if (role == null) return;

            var user = guild.GetUser(userId);
            if (user == null) return;

            await user.RemoveRoleAsync(role);
        }

        public bool HasSameColor(SocketGuildUser user, FColor color)
        {
            if (user == null) return false;

            var colorNumeric = (uint)color;
            return user.Roles.Any(x => x.Name == colorNumeric.ToString());
        }

        public async Task<bool> SetUserColorAsync(SocketGuildUser user, ulong adminRole, FColor color)
        {
            if (user == null) return false;

            var colorNumeric = (uint)color;
            var aRole = user.Guild.GetRole(adminRole);
            if (aRole == null) return false;

            var cRole = user.Guild.Roles.FirstOrDefault(x => x.Name == colorNumeric.ToString());
            if (cRole == null)
            {
                var dColor = new Color(colorNumeric);
                var createdRole = await user.Guild.CreateRoleAsync(colorNumeric.ToString(), GuildPermissions.None, dColor, false, false);
                await createdRole.ModifyAsync(x => x.Position = aRole.Position + 1);
                await user.AddRoleAsync(createdRole);
                return true;
            }

            if (!user.Roles.Contains(cRole))
                await user.AddRoleAsync(cRole);

            return true;
        }

        public async Task RomoveUserColorAsync(SocketGuildUser user, FColor ignored = FColor.None)
        {
            if (user == null) return;

            foreach (uint color in Enum.GetValues(typeof(FColor)))
            {
                if (color == (uint)ignored) continue;

                var cR = user.Roles.FirstOrDefault(x => x.Name == color.ToString());
                if (cR != null)
                {
                    if (cR.Members.Count() == 1)
                    {
                        await cR.DeleteAsync();
                        return;
                    }
                    await user.RemoveRoleAsync(cR);
                }
            }
        }

        public async Task RemoveUserRainbowColorAsync(SocketGuildUser user, string roleNameStart)
        {
            if (user == null) return;

            var allRoles = user.Roles.Where(x => x.Name.StartsWith(roleNameStart)).ToList();
            foreach (var role in allRoles)
            {
                await user.RemoveRoleAsync(role);
            }
        }

        private const int TopSize = 50;
        // cards of removed users are kept on this account, it is never shown in the top
        private const ulong FakeUserId = 1;

        private static readonly Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions TopCacheOptions
            = new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6) };

        public Task<List<TopEntry>> GetTopUsers(Database.DatabaseContext db, TopType type)
            => QueryCache.GetOrLoadAsync(db, $"top-users-{type}", () => LoadTopUsersAsync(db, type), TopCacheOptions);

        private async Task<List<TopEntry>> LoadTopUsersAsync(Database.DatabaseContext db, TopType type)
        {
            // ties keep the order the dropped single-column indexes gave them
            var users = await OrderUsersByTop(db.Users.AsQueryable().Include(x => x.GameDeck).Where(x => x.Id != FakeUserId).AsNoTracking(), type)
                .ThenByDescending(x => (long)x.Id).Take(TopSize).ToListAsync();

            var ids = users.Select(x => x.Id).ToList();
            var cards = db.Cards.AsQueryable().AsNoTracking();

            switch (type)
            {
                case TopType.Cards:
                    var counts = await cards.Where(x => ids.Contains(x.GameDeckId)).GroupBy(x => x.GameDeckId)
                        .Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
                    return users.Select(x => new TopEntry(x.Id, $"{counts.GetValueOrDefault(x.Id)}")).ToList();

                case TopType.CardsPower:
                    var rarities = (await cards.Where(x => ids.Contains(x.GameDeckId)).GroupBy(x => new { x.GameDeckId, x.Rarity })
                        .Select(x => new { x.Key.GameDeckId, x.Key.Rarity, Count = x.Count() }).ToListAsync()).ToLookup(x => x.GameDeckId);
                    return users.Select(x => new TopEntry(x.Id, UserExtension.FormatCardCountStats(rarities[x.Id].ToDictionary(r => r.Rarity, r => r.Count)))).ToList();

                case TopType.Card:
                    var entries = new List<TopEntry>();
                    foreach (var user in users)
                    {
                        var best = await cards.Where(x => x.GameDeckId == user.Id).OrderByDescending(x => x.CardPower).FirstOrDefaultAsync();
                        entries.Add(new TopEntry(user.Id, best?.GetString(false, false, true) ?? "---"));
                    }
                    return entries;

                default:
                    return users.Select(x => new TopEntry(x.Id, x.GetViewValueForTop(type))).ToList();
            }
        }

        private IOrderedQueryable<User> OrderUsersByTop(IQueryable<User> list, TopType type)
        {
            switch (type)
            {
                default:
                case TopType.Level:
                    return list.OrderByDescending(x => x.ExpCnt);

                case TopType.ScCnt:
                    return list.OrderByDescending(x => x.ScCnt);

                case TopType.TcCnt:
                    return list.OrderByDescending(x => x.TcCnt);

                case TopType.AcCnt:
                    return list.OrderByDescending(x => x.AcCnt);

                case TopType.PcCnt:
                    return list.OrderByDescending(x => x.GameDeck.PVPCoins);

                case TopType.Posts:
                    return list.OrderByDescending(x => x.MessagesCnt);

                case TopType.PostsMonthly:
                    return list.Where(x => _time.Now().Month == x.MeasureDate.Month && _time.Now().Year == x.MeasureDate.Year).OrderByDescending(x => x.MessagesCnt - x.MessagesCntAtDate);

                case TopType.PostsMonthlyCharacter:
                    return list.Where(x => _time.Now().Month == x.MeasureDate.Month && _time.Now().Year == x.MeasureDate.Year && x.MessagesCnt - x.MessagesCntAtDate > 0).OrderByDescending(x => x.CharacterCntFromDate / (x.MessagesCnt - x.MessagesCntAtDate));

                case TopType.Commands:
                    return list.OrderByDescending(x => x.CommandsCnt);

                case TopType.Card:
                    return list.OrderByDescending(x => x.GameDeck.Cards.Max(c => c.CardPower));

                case TopType.Cards:
                    return list.OrderByDescending(x => x.GameDeck.Cards.Count);

                case TopType.CardsPower:
                    return list.OrderByDescending(x => x.GameDeck.Cards.Sum(c => c.CardPower));

                case TopType.Karma:
                    return list.OrderByDescending(x => x.GameDeck.Karma);

                case TopType.KarmaNegative:
                    return list.OrderBy(x => x.GameDeck.Karma);

                case TopType.Pvp:
                    return list.Where(x => x.GameDeck.GlobalPVPRank > 0).OrderByDescending(x => x.GameDeck.GlobalPVPRank);

                case TopType.PvpSeason:
                    return list.Where(x => _time.Now().Month == x.GameDeck.PVPSeasonBeginDate.Month && _time.Now().Year == x.GameDeck.PVPSeasonBeginDate.Year && x.GameDeck.SeasonalPVPRank > 0).OrderByDescending(x => x.GameDeck.SeasonalPVPRank);
            }
        }

        public List<string> BuildListView(IEnumerable<TopEntry> list, SocketGuild guild)
        {
            var view = new List<string>();

            foreach (var entry in list)
            {
                var bUsr = guild.GetUser(entry.UserId);
                if (bUsr == null) continue;

                view.Add($"{bUsr.Mention}: {entry.Value}");
            }

            return view;
        }

        public Stream GetColorList(PocketWaifu.CurrencyType currency)
        {
            using (var image = _img.GetFColorsView(currency))
            {
                return image.ToWebpStream();
            }
        }

        private Profiles.ProfileStore _store;
        public Profiles.ProfileStore Store => _store ??= new Profiles.ProfileStore(_img, _time);

        // the colour of the account's highest role on the guild, grey without one
        public static string RoleColorHex(IUser account)
        {
            var color = (account as SocketGuildUser)?.Roles.OrderByDescending(x => x.Position).FirstOrDefault()?.Colors.PrimaryColor ?? Color.Default;
            if (color == Color.Default)
                color = Color.DarkerGrey;
            return "#" + color.RawValue.ToString("X6");
        }

        private async Task<T> FromShindenAsync<T>(string what, Func<Task<T>> request) where T : class
        {
            try
            {
                return await request();
            }
            catch (Exception ex)
            {
                _logger.LogError($"Profile: shinden {what}: {ex.Message}");
                return null;
            }
        }

        // what the profile of layers shows of a player; the user needs its deck with all cards
        public async Task<Profiles.ProfileRenderData> GetLayeredDataAsync(Database.Models.User botUser, Profiles.ProfileLayout layout, IUser account, long topPosition,
            IReadOnlyDictionary<long, string> pictures = null)
        {
            var deck = botUser.GameDeck;
            var cards = deck?.Cards?.ToList() ?? new List<Card>();
            var lists = layout.LayersOf<Profiles.ListPanelLayer>().Where(x => !x.Hidden).ToList();
            var wantsRecent = lists.Where(x => x.Recent > 0).ToList();

            ShindenCompat.Models.IUserInfo shinden = null;
            List<ShindenCompat.Models.ILastWatched> watched = null;
            List<ShindenCompat.Models.ILastReaded> read = null;
            if (botUser.Shinden != 0)
            {
                var info = FromShindenAsync("user", async () => { var r = await _shClient.User.GetAsync(botUser.Shinden); return r.IsSuccessStatusCode() ? r.Body : null; });
                var lastWatched = wantsRecent.Any(x => !x.Manga)
                    ? FromShindenAsync("last watched", async () => { var r = await _shClient.User.GetLastWatchedRangesAsync(botUser.Shinden); return r.IsSuccessStatusCode() ? r.Body : null; })
                    : Task.FromResult<List<ShindenCompat.Models.ILastWatched>>(null);
                var lastRead = wantsRecent.Any(x => x.Manga)
                    ? FromShindenAsync("last read", async () => { var r = await _shClient.User.GetLastReadRangesAsync(botUser.Shinden); return r.IsSuccessStatusCode() ? r.Body : null; })
                    : Task.FromResult<List<ShindenCompat.Models.ILastReaded>>(null);
                await Task.WhenAll(info, lastWatched, lastRead);
                (shinden, watched, read) = (await info, await lastWatched, await lastRead);
            }

            var level = botUser.Level;
            var from = ExperienceManager.CalculateExpForLevel(level);
            var to = ExperienceManager.CalculateExpForLevel(level + 1);
            var progress = to > from ? Math.Clamp((botUser.ExpCnt - from) / (double)(to - from), 0, 1) : 0;

            var karma = deck == null ? Profiles.KarmaLook.None
                : deck.CanCreateDemon() ? Profiles.KarmaLook.Demon
                : deck.CanCreateAngel() ? Profiles.KarmaLook.Angel
                : deck.IsNeutral() ? Profiles.KarmaLook.Neutral : Profiles.KarmaLook.None;

            var byId = cards.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First());
            pictures ??= new Dictionary<long, string>();

            return new Profiles.ProfileRenderData
            {
                Nick = account?.GetUserNickInGuild() ?? shinden?.Name ?? "",
                Rank = botUser.Id == 1 ? "Safeguard" : shinden?.Rank ?? "",
                AvatarUrl = account?.GetUserOrDefaultAvatarUrl(true),
                RoleColor = RoleColorHex(account),
                Top = topPosition,
                Level = level,
                LevelProgress = progress,
                Messages = botUser.MessagesCnt,
                Sc = botUser.ScCnt,
                Tc = botUser.TcCnt,
                Ac = botUser.AcCnt,
                Ct = deck?.CTCnt ?? 0,
                Pc = deck?.PVPCoins ?? 0,
                Cards = cards.Count,
                Limit = deck?.MaxNumberOfCards ?? 0,
                Karma = karma,
                Rarities = cards.Where(x => !x.FromFigure).GroupBy(x => x.Rarity).ToDictionary(x => x.Key, x => x.Count()),
                Ultimates = cards.Count(x => x.FromFigure),
                CustomImages = cards.Count(x => !string.IsNullOrEmpty(x.CustomImage)),
                CustomBorders = cards.Count(x => !string.IsNullOrEmpty(x.CustomBorder)),
                Waifu = (deck != null && (deck.Waifu != 0 || deck.PremiumWaifu != 0) ? deck.GetWaifuCard() : null)
                    ?? (botUser.Id == AccountMove.BotAccount ? BotStandInWaifu(cards) : null),
                Gallery = deck == null ? new List<Card>() : _img.ProfileGalleryCards(botUser, 12),
                Card = id => byId.TryGetValue(id, out var card) ? card : null,
                Anime = ImageProcessing.ToProfileAnime(shinden?.ListStats, watched),
                Manga = ImageProcessing.ToProfileManga(shinden?.ListStats, read),
                ImagePath = id => pictures.TryGetValue(id, out var path) ? path : null,
            };
        }

        public const int BotStandInTopWanted = 10;

        // the bot has no waifu of its own, a card with its own art or one of the most wanted stands in
        public static Card BotStandInWaifu(IEnumerable<Card> cards)
        {
            var list = cards.ToList();
            var candidates = list.Where(x => !string.IsNullOrEmpty(x.CustomImage))
                .Concat(list.Where(x => x.WhoWantsCount > 0).OrderByDescending(x => x.WhoWantsCount).Take(BotStandInTopWanted))
                .Distinct().ToList();

            return candidates.Count > 0 ? Fun.GetOneRandomFrom(candidates) : null;
        }

        public List<Card> GalleryCards(Database.Models.User botUser, int count) => _img.ProfileGalleryCards(botUser, count);

        public static async Task<Dictionary<long, string>> GetPicturePathsAsync(Database.DatabaseContext db, ulong userId)
            => (await Profiles.ProfileStore.GetPicturesAsync(db, userId)).ToDictionary(x => (long)x.Id, x => x.File);

        // the profile of layers of a player as stored, converted from the old one on the way; the user needs its deck with all cards
        public async Task<SixLabors.ImageSharp.Image> GetLayeredProfileImageAsync(Database.DatabaseContext db, Database.Models.User botUser, IUser account, long topPosition,
            Profiles.ProfileLayout layout = null)
        {
            layout ??= (await Store.LoadAsync(db, botUser)).Layout;
            var data = await GetLayeredDataAsync(botUser, layout, account, topPosition, await GetPicturePathsAsync(db, botUser.Id));
            return await _img.GetLayeredProfileAsync(layout, data);
        }
    }
}