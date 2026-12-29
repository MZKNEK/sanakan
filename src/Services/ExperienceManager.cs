#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AsyncKeyedLock;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Services.Executor;
using Sanakan.Services.Time;

namespace Sanakan.Services
{
    public class ExperienceManager
    {
        private const double SAVE_AT = 5;
        private const double LM = 0.35;

        private readonly AsyncNonKeyedLocker _messageLock = new AsyncNonKeyedLocker(1);
        private Dictionary<ulong, double> _exp;
        private Dictionary<ulong, ulong> _messages;
        private Dictionary<ulong, ulong> _commands;
        private Dictionary<ulong, DateTime> _saved;
        private Dictionary<ulong, ulong> _characters;

        private DiscordSocketClient _client;
        private ImageProcessing _img;
        private IExecutor _executor;
        private ISystemTime _time;
        private IConfig _config;
        private ILogger _logger;

        public ExperienceManager(DiscordSocketClient client, IExecutor executor, IConfig config,
            ImageProcessing img, ISystemTime time, ILogger logger)
        {
            _executor = executor;
            _client = client;
            _config = config;
            _time = time;
            _img = img;
            _logger = logger;

            _exp = new Dictionary<ulong, double>();
            _saved = new Dictionary<ulong, DateTime>();
            _messages = new Dictionary<ulong, ulong>();
            _commands = new Dictionary<ulong, ulong>();
            _characters = new Dictionary<ulong, ulong>();

            if (!BuildInfo.IsDebug)
                _client.MessageReceived += HandleMessageAsync;
        }

        public static long CalculateExpForLevel(long level, double lm = LM) => (level <= 0) ? 0 : Convert.ToInt64(Math.Floor(Math.Pow(level / lm, 2)) + 1);
        public static long CalculateLevel(long exp, double lm = LM) => Convert.ToInt64(Math.Floor(lm * Math.Sqrt(exp)));

        protected virtual Database.DatabaseContext CreateDatabaseContext() => new Database.DatabaseContext(_config);

        public static Discord.Color? GetLevelRoleColor(Database.Models.Configuration.GuildOptions config, SocketGuild guild, long level)
        {
            if (config?.RolesPerLevel == null || level <= 0)
                return null;

            return config.RolesPerLevel.Where(x => x.Level == (ulong)level).Select(x => guild.GetRole(x.Role))
                .Where(x => x != null).OrderByDescending(x => x.Position).FirstOrDefault()?.Colors.PrimaryColor;
        }

        public async Task NotifyAboutLevelAsync(SocketGuildUser user, ISocketMessageChannel channel, long level)
        {
            Discord.Color? highlight;
            using (var db = CreateDatabaseContext())
            {
                highlight = GetLevelRoleColor(await db.GetCachedGuildFullConfigAsync(user.Guild.Id), user.Guild, level);
            }

            using (var badge = await _img.GetLevelUpBadgeAsync(user.GetUserNickInGuild(),
                level, user.GetUserOrDefaultAvatarUrl(true), user.Roles.OrderByDescending(x => x.Position).First().Colors.PrimaryColor, highlight))
            {
                using (var badgeStream = badge.ToWebpStream())
                {
                    await channel.SendFileWithRetryAsync(badgeStream, $"{user.Id}.webp");
                }
            }
        }

        private async Task HandleMessageAsync(SocketMessage message)
        {
            if (message.Author.IsBot || message.Author.IsWebhook) return;

            var user = message.Author as SocketGuildUser;
            if (user == null) return;

            if (_config.Get().BlacklistedGuilds.Any(x => x == user.Guild.Id))
                return;

            using (await _messageLock.LockAsync().ConfigureAwait(false))
            {
                await HandleUserMessageAsync(user, message);
            }
        }

        private async Task HandleUserMessageAsync(SocketGuildUser user, SocketMessage message)
        {
            ulong parentId = 0;
            bool countMsg = true;
            bool calculateExp = false;

            switch (message.Channel.GetChannelType())
            {
                case ChannelType.Text:
                case ChannelType.PrivateThread:
                case ChannelType.PublicThread:
                    calculateExp = true;
                    if (message.Channel is SocketThreadChannel stc)
                        parentId = stc.CategoryId ?? 0;
                break;

                default:
                break;
            }

            using (var db = new Database.DatabaseContext(_config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(user.Guild.Id);
                if (config != null)
                {
                    var role = user.Guild.GetRole(config.UserRole);
                    if (role != null)
                    {
                        if (!user.Roles.Contains(role))
                            return;
                    }

                    if (calculateExp && config.ChannelsWithoutExp != null)
                    {
                        if (config.ChannelsWithoutExp.Any(x => x.Channel == message.Channel.Id || x.Channel == parentId))
                            calculateExp = false;
                    }

                    if (countMsg && config.IgnoredChannels != null)
                    {
                        if (config.IgnoredChannels.Any(x => x.Channel == message.Channel.Id || x.Channel == parentId))
                        {
                            calculateExp = false;
                            countMsg = false;
                        }
                    }
                }

                if (!countMsg)
                    return;

                if (!_messages.Any(x => x.Key == user.Id))
                {
                    if (!db.Users.AsNoTracking().Any(x => x.Id == user.Id))
                    {
                        var task = CreateUserTask(user);
                        await _executor.TryAdd(new Executable("add user", task, user.Id, reason: "auto:nowy gracz"), TimeSpan.FromSeconds(1));
                    }
                }
            }

            CountMessage(user.Id, message.Content.IsCommand(_config.Get().Prefix));
            await CalculateExpAndCreateTaskAsync(user, message, calculateExp);
        }

        private bool CheckLastSave(ulong userId)
        {
            if (!_saved.Any(x => x.Key == userId))
            {
                _saved.Add(userId, _time.Now());
                return false;
            }

            return (_time.Now() - _saved[userId].AddMinutes(30)).TotalSeconds > 1;
        }

        private void CountMessage(ulong userId, bool isCommand)
        {
            if (!_messages.Any(x => x.Key == userId))
                _messages.Add(userId, 1);
            else
                _messages[userId]++;

            if (!_commands.Any(x => x.Key == userId))
                _commands.Add(userId, isCommand ? 1u : 0u);
            else
                if (isCommand)
                _commands[userId]++;
        }

        private void CountCharacters(ulong userId, ulong characters)
        {
            if (!_characters.Any(x => x.Key == userId))
                _characters.Add(userId, characters);
            else
                _characters[userId] += characters;
        }

        private async Task CalculateExpAndCreateTaskAsync(SocketGuildUser user, SocketMessage message, bool calculateExp)
        {
            var exp = GetPointsFromMsg(message);
            if (!calculateExp) exp = 0;

            _exp.TryGetValue(user.Id, out var saved);
            saved += exp;
            _exp[user.Id] = saved;
            var saveDue = CheckLastSave(user.Id);
            if (saved < SAVE_AT && !saveDue) return;

            var fullP = (long) Math.Floor(saved);
            var messages = _messages[user.Id];
            var commands = _commands[user.Id];
            var characters = _characters[user.Id];
            var task = CreateTask(user, message.Channel, fullP, messages, commands, characters, calculateExp);

            if (!await _executor.TryAdd(new Executable("add exp", task, user.Id, reason: "auto:aktywność"), TimeSpan.FromSeconds(1)))
                return;

            _exp[user.Id] -= fullP;
            _characters[user.Id] -= characters;
            _messages[user.Id] -= messages;
            _commands[user.Id] -= commands;
            _saved[user.Id] = _time.Now();
        }

        private double GetPointsFromMsg(SocketMessage message)
        {
            int emoteChars = message.Tags.CountEmotesTextLenght();
            int linkChars = message.Content.CountLinkTextLength();
            int nonWhiteSpaceChars = message.Content.Count(c => c != ' ');
            int quotedChars = message.Content.CountQuotedTextLength();
            double charsThatMatters = nonWhiteSpaceChars - linkChars - emoteChars - quotedChars;

            CountCharacters(message.Author.Id, (ulong)(charsThatMatters < 1 ? 1 : charsThatMatters));
            return GetExpPointBasedOnCharCount(charsThatMatters);
        }

        private double GetExpPointBasedOnCharCount(double charCount)
        {
            var tmpCnf = _config.Get();
            double cpp = tmpCnf.Exp.CharPerPoint;
            double min = tmpCnf.Exp.MinPerMessage;
            double max = tmpCnf.Exp.MaxPerMessage;

            double experience = charCount / cpp;
            if (experience < min) return min;
            if (experience > max) return max;
            return experience;
        }

        private long CheckFloodAndReturnExp(long exp, Database.Models.User botUser)
        {
            var fMn = botUser.TimeStatuses.FirstOrDefault(x => x.Type == Database.Models.StatusType.Flood);
            if (fMn == null)
            {
                fMn = Database.Models.StatusType.Flood.NewTimeStatus();
                botUser.TimeStatuses.Add(fMn);
            }

            if (!fMn.IsActive(_time.Now()))
                fMn.IValue = 101;

            fMn.EndsAt = _time.Now().AddMinutes(10);
            if (--fMn.IValue < 20) fMn.IValue = 20;
            double ratio = fMn.IValue / 100d;

            return (long) (exp * ratio);
        }

        private Func<Task> CreateUserTask(SocketGuildUser user)
        {
            return new Func<Task>(async () =>
            {
                using (var db = new Database.DatabaseContext(_config))
                {
                    if (!db.Users.Any(x => x.Id == user.Id))
                    {
                        var bUser = new Database.Models.User().Default(user.Id, _time.Now());
                        db.Users.Add(bUser);
                        await db.SaveChangesAsync();
                    }
                }
            });
        }

        private void ApplyProgress(Database.Models.User user, long exp, ulong messages, ulong commands, ulong characters)
        {
            if ((_time.Now() - user.MeasureDate.AddMonths(1)).TotalSeconds > 1)
            {
                user.MeasureDate = new DateTime(_time.Now().Year, _time.Now().Month, 1);
                user.MessagesCntAtDate = user.MessagesCnt;
                user.CharacterCntFromDate = characters;
            }
            else
                user.CharacterCntFromDate += characters;

            if (exp > 0)
                user.ExpCnt += Math.Max(CheckFloodAndReturnExp(exp, user), 1);

            user.MessagesCnt += messages;
            user.CommandsCnt += commands;
        }

        private Func<Task> CreateTask(SocketGuildUser user, ISocketMessageChannel channel, long exp, ulong messages, ulong commands, ulong characters, bool calculateExp)
        {
            return async () =>
            {
                try
                {
                    await SaveProgressAsync(user, channel, exp, messages, commands, characters, calculateExp);
                }
                catch
                {
                    // Return the progress, so the next save includes it.
                    using (await _messageLock.LockAsync().ConfigureAwait(false))
                    {
                        _exp[user.Id] += exp;
                        _messages[user.Id] += messages;
                        _commands[user.Id] += commands;
                        _characters[user.Id] += characters;
                    }
                    throw;
                }
            };
        }

        private async Task SaveProgressAsync(SocketGuildUser user, ISocketMessageChannel channel, long exp, ulong messages, ulong commands, ulong characters, bool calculateExp)
        {
            using (var db = CreateDatabaseContext())
            {
                db.SuppressCacheInvalidation = true;
                var usr = await db.GetUserOrCreateLightAsync(user.Id, _time);
                if (usr == null) throw new InvalidOperationException("Experience user was not loaded.");

                ApplyProgress(usr, exp, messages, commands, characters);

                var newLevel = CalculateLevel(usr.ExpCnt);
                bool levelChanged = newLevel != usr.Level && calculateExp && exp > 0;
                if (levelChanged)
                {
                    usr.Level = newLevel;
                    await db.UserActivities.AddAsync(new UserActivityBuilder(_time)
                        .WithUser(usr, user).WithType(Database.Models.ActivityType.LevelUp, (ulong)newLevel).Build());
                }

                await db.SaveChangesAsync();

                if (levelChanged)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            // poziom zmienia się rzadko, a pełny cache usera trzymamy długo - unieważnij go przy awansie
                            QueryCache.ExpireTag(new string[] { CacheTags.User(usr.Id) });
                            await NotifyAboutLevelAsync(user, channel, newLevel);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError($"Exp: level notify: {ex}");
                        }
                    });
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (!calculateExp) return;
                        using var configDb = CreateDatabaseContext();
                        var config = await configDb.GetCachedGuildFullConfigAsync(user.Guild.Id);
                        if (config == null) return;

                        foreach (var lvlRole in config.RolesPerLevel)
                        {
                            var role = user.Guild.GetRole(lvlRole.Role);
                            if (role == null) continue;

                            bool hasRole = user.Roles.Any(x => x.Id == role.Id);
                            if (newLevel >= (long)lvlRole.Level)
                            {
                                if (!hasRole)
                                    await user.AddRoleAsync(role);
                            }
                            else if (hasRole)
                            {
                                await user.RemoveRoleAsync(role);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"Exp: level roles: {ex}");
                    }
                });
            }
        }
    }
}
