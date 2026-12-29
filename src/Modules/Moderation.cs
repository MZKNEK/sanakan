#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Sanakan.Config;
using Sanakan.Database.Models;
using Sanakan.Database.Models.Management;
using Sanakan.Extensions;
using Sanakan.Preconditions;
using Sanakan.Services;
using Sanakan.Services.Commands;
using Sanakan.Services.Time;
using Sanakan.ShindenCompat;

namespace Sanakan.Modules
{
    [Name("Moderacja"), Group("mod"), DontAutoLoad]
    public class Moderation : SanakanModuleBase<SocketCommandContext>
    {
        private IConfig _config;
        private ISystemTime _time;
        private Services.Helper _helper;
        private ShindenClient _shClient;
        private Services.Profile _profile;
        private Services.Moderator _moderation;
        private Services.ScamImages.ScamImageScanner _scamImages;

        private static readonly string[] _scamImageExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };

        public Moderation(Services.Helper helper, Services.Moderator moderation, Services.Profile prof,
            ShindenClient sh, IConfig config, ISystemTime time,
            Services.ScamImages.ScamImageScanner scamImages)
        {
            _time = time;
            _shClient = sh;
            _profile = prof;
            _config = config;
            _helper = helper;
            _moderation = moderation;
            _scamImages = scamImages;
        }

        [Command("kasujs", RunMode = RunMode.Async)]
        [Alias("prunes")]
        [Summary("usuwa podaną wiadomość")]
        [Remarks("62342345245"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task DeleteMesegeAsync([Summary("id wiadomości")] ulong id = 0)
        {
            if (id == 0 && Context.Message.Reference != null && Context.Message.Reference.MessageId.IsSpecified)
                id = Context.Message.Reference.MessageId.Value;

            await Context.Message.DeleteAsync();

            if (id != 0)
            {
                var dmsg = await Context.Channel.GetMessageAsync(id);
                if (dmsg != null)
                    await dmsg.DeleteAsync();
            }
        }

        [Command("kasuj", RunMode = RunMode.Async)]
        [Alias("prune")]
        [Summary("usuwa x ostatnich wiadomości")]
        [Remarks("12"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task DeleteMesegesAsync([Summary("liczba wiadomości")] int count)
        {
            if (count < 1)
                return;

            if (count > 300)
                count = 300;

            await Context.Message.DeleteAsync();
            if (Context.Channel is ITextChannel channel)
            {
                var enumerable = await channel.GetMessagesAsync(count).FlattenAsync();
                try
                {
                    await channel.DeleteMessagesAsync(enumerable).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await SafeReplyAsync("", embed: $"Wiadomości są zbyt stare.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeReplyAsync("", embed: $"Usunięto {Polish.Count(count, "ostatnią wiadomość", "ostatnie wiadomości", "ostatnich wiadomości")}.".ToEmbedMessage(EMType.Bot).Build());
            }
        }

        [Command("kasuju", RunMode = RunMode.Async)]
        [Alias("pruneu")]
        [Summary("usuwa wiadomości danego użytkownika")]
        [Remarks("Karna"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task DeleteUserMesegesAsync([Summary("nazwa użytkownika")] SocketGuildUser user)
        {
            await Context.Message.DeleteAsync();
            if (Context.Channel is ITextChannel channel)
            {
                var enumerable = await channel.GetMessagesAsync().FlattenAsync();
                var userMessages = enumerable.Where(x => x.Author.Id == user.Id);
                try
                {
                    await channel.DeleteMessagesAsync(userMessages).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await SafeReplyAsync("", embed: $"Wiadomości są zbyt stare.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await SafeReplyAsync("", embed: $"Usunięto wiadomości {user.Mention}.".ToEmbedMessage(EMType.Bot).Build());
            }
        }

        [Command("ban")]
        [Summary("banuje użytkownika")]
        [Remarks("Karna"), RequireAdminRole, Priority(1)]
        public async Task BanUserAsync([Summary("nazwa użytkownika")] SocketGuildUser user, [Summary("czas trwania w godzinach")] long duration, [Summary("powód")][Remainder] string reason = "nie podano")
        {
            if (duration < 1) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config == null)
                {
                    await SafeReplyAsync("", embed: "Serwer nie jest poprawnie skonfigurowany.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var notifChannel = Context.Guild.GetTextChannel(config.NotificationChannel);

                var usr = Context.User as SocketGuildUser;
                var info = _moderation.GetBanUserInfo(user, duration, reason);
                await _moderation.NotifyAboutPenaltyAsync(user, notifChannel, info, $"{usr.GetUserNickInGuild()}");
                await _moderation.BanUserAsync(user, info, db);

                await SafeReplyAsync("", embed: $"{user.Mention} został {PenaltyFormat.Applied(info)}.".ToEmbedMessage(EMType.Success)
                    .WithImageUrl(Services.Fun.GetRandomMuteReactionGif()).Build());
            }
        }

        [Command("mute modifier")]
        [Summary("dodaje modyfikację muta")]
        [Remarks("Karna"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageRoles), Priority(1)]
        public async Task SetMuteModifierAsync([Summary("nazwa użytkownika")] SocketGuildUser user, [Summary("czas w godzinach (0 - kasacja)")] long duration, [Summary("typ (Constant/Growing)")] ModifierType type)
        {
            if (duration < 0) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var mod = await db.MuteModifiers.FirstOrDefaultAsync(x => x.User == user.Id && x.Guild == Context.Guild.Id);
                if (mod != null && duration == 0)
                {
                    db.MuteModifiers.Remove(mod);
                    await db.SaveChangesAsync();
                    await SafeReplyAsync("", embed: ConfigFormat.MuteModifierRemoved(user.Mention).ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                if (mod == null)
                {
                    mod = new MuteModifier
                    {
                        Count = 0,
                        Type = type,
                        User = user.Id,
                        Value = duration,
                        Guild = Context.Guild.Id,
                    };
                    db.MuteModifiers.Add(mod);
                }
                else
                {
                    mod.Value = duration;
                    mod.Type = type;
                }

                await db.SaveChangesAsync();
            }

            await SafeReplyAsync("", embed: ConfigFormat.MuteModifierSet(user.Mention, duration, type).ToEmbedMessage(EMType.Success).Build());
        }

        [Command("mute")]
        [Summary("wycisza użytkownika")]
        [Remarks("Karna"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageRoles), Priority(1)]
        public async Task MuteUserAsync([Summary("nazwa użytkownika")] SocketGuildUser user, [Summary("czas trwania w godzinach")] long duration, [Summary("powód")][Remainder] string reason = "nie podano")
        {
            if (duration < 1) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config == null)
                {
                    await SafeReplyAsync("", embed: "Serwer nie jest poprawnie skonfigurowany.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var notifChannel = Context.Guild.GetTextChannel(config.NotificationChannel);
                var userRole = Context.Guild.GetRole(config.UserRole);
                var muteRole = Context.Guild.GetRole(config.MuteRole);

                if (muteRole == null)
                {
                    await SafeReplyAsync("", embed: "Rola wyciszająca nie jest ustawiona.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (user.Roles.Contains(muteRole))
                {
                    await SafeReplyAsync("", embed: $"{user.Mention} już jest wyciszony.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var usr = Context.User as SocketGuildUser;
                var info = await _moderation.MuteUserAsync(user, muteRole, null, userRole, db, duration, reason);
                await _moderation.NotifyAboutPenaltyAsync(user, notifChannel, info, $"{usr.GetUserNickInGuild()}");

                await SafeReplyAsync("", embed: $"{user.Mention} został {PenaltyFormat.Applied(info)}.".ToEmbedMessage(EMType.Success)
                    .WithImageUrl(Services.Fun.GetRandomMuteReactionGif()).Build());
            }
        }

        [Command("mute mod")]
        [Summary("wycisza moderatora")]
        [Remarks("Karna"), RequireAdminRole, Priority(1)]
        public async Task MuteModUserAsync([Summary("nazwa użytkownika")] SocketGuildUser user, [Summary("czas trwania w godzinach")] long duration, [Summary("powód")][Remainder] string reason = "nie podano")
        {
            if (duration < 1) return;

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config == null)
                {
                    await SafeReplyAsync("", embed: "Serwer nie jest poprawnie skonfigurowany.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var notifChannel = Context.Guild.GetTextChannel(config.NotificationChannel);
                var muteModRole = Context.Guild.GetRole(config.ModMuteRole);
                var userRole = Context.Guild.GetRole(config.UserRole);
                var muteRole = Context.Guild.GetRole(config.MuteRole);

                if (muteRole == null)
                {
                    await SafeReplyAsync("", embed: "Rola wyciszająca nie jest ustawiona.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (muteModRole == null)
                {
                    await SafeReplyAsync("", embed: "Rola wyciszająca moderatora nie jest ustawiona.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (user.Roles.Contains(muteRole))
                {
                    await SafeReplyAsync("", embed: $"{user.Mention} już jest wyciszony.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var usr = Context.User as SocketGuildUser;
                var info = await _moderation.MuteUserAsync(user, muteRole, muteModRole, userRole, db, duration, reason, config.ModeratorRoles);
                await _moderation.NotifyAboutPenaltyAsync(user, notifChannel, info, $"{usr.GetUserNickInGuild()}");

                await SafeReplyAsync("", embed: $"{user.Mention} został {PenaltyFormat.Applied(info)}.".ToEmbedMessage(EMType.Success)
                    .WithImageUrl(Services.Fun.GetRandomMuteReactionGif()).Build());
            }
        }

        [Command("mute")]
        [Summary("wycisza autora wiadomości, na którą odpowiadasz")]
        [Remarks("4 spam"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageRoles), RequireReply, Priority(1)]
        public async Task MuteRepliedUserAsync([Summary("czas trwania w godzinach")] long duration, [Summary("powód")][Remainder] string reason = "nie podano")
        {
            var user = await GetRepliedUserAsync(duration);
            if (user != null)
                await MuteUserAsync(user, duration, reason);
        }

        [Command("mute mod")]
        [Summary("wycisza moderatora, na którego wiadomość odpowiadasz")]
        [Remarks("4 spam"), RequireAdminRole, RequireReply, Priority(1)]
        public async Task MuteRepliedModUserAsync([Summary("czas trwania w godzinach")] long duration, [Summary("powód")][Remainder] string reason = "nie podano")
        {
            var user = await GetRepliedUserAsync(duration);
            if (user != null)
                await MuteModUserAsync(user, duration, reason);
        }

        private async Task<SocketGuildUser> GetRepliedUserAsync(long duration)
        {
            // an id of someone who is not a member falls through to this overload as the duration
            if (duration > uint.MaxValue)
            {
                await SafeReplyAsync("", embed: "Odpowiadając na wiadomość, nie podawaj użytkownika.".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            var message = await Context.Channel.GetMessageAsync(Context.Message.Reference.MessageId.Value);
            var user = message == null ? null : Context.Guild.GetUser(message.Author.Id);
            if (user == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono autora tej wiadomości na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return null;
            }

            return user;
        }

        [Command("unmute")]
        [Summary("zdejmuje wyciszenie z użytkownika")]
        [Remarks("Karna"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageRoles), Priority(1)]
        public async Task UnmuteUserAsync([Summary("nazwa użytkownika")] SocketGuildUser user)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config == null)
                {
                    await SafeReplyAsync("", embed: "Serwer nie jest poprawnie skonfigurowany.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var muteRole = Context.Guild.GetRole(config.MuteRole);
                var muteModRole = Context.Guild.GetRole(config.ModMuteRole);
                if (muteRole == null)
                {
                    await SafeReplyAsync("", embed: "Rola wyciszająca nie jest ustawiona.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (!user.Roles.Contains(muteRole))
                {
                    await SafeReplyAsync("", embed: $"{user.Mention} nie jest wyciszony.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                await _moderation.UnmuteUserAsync(user, muteRole, muteModRole, db);
            }

            await SafeReplyAsync("", embed: $"{user.Mention} już nie jest wyciszony.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("wyciszeni", RunMode = RunMode.Async)]
        [Alias("show muted")]
        [Summary("wyświetla listę wyciszonych użytkowników")]
        [Remarks(""), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageRoles)]
        public async Task ShowMutedUsersAsync()
        {
            using (var mdb = new Database.DatabaseContext(Config))
            {
                await SafeReplyAsync("", embed: await _moderation.GetMutedListAsync(mdb, Context));
            }
        }

        [Command("prefix")]
        [Summary("ustawia prefix serwera (niepodanie - reset)")]
        [Remarks("."), RequireAdminRole]
        public async Task SetPrefixPerServerAsync([Summary("nowy prefix")] string prefix = null)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                config.Prefix = prefix;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: ConfigFormat.PrefixSet(prefix, Config.Get().Prefix).ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("przywitaniepw")]
        [Alias("welcomepw")]
        [Summary("ustawia/wyświetla wiadomość przywitania wysyłanego na pw")]
        [Remarks("No elo ^mention!"), RequireAdminRole]
        public async Task SetOrShowWelcomeMessagePWAsync([Summary("wiadomość (off - wyłączenie)")][Remainder] string messsage = null)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (messsage == null)
                {
                    await SafeReplyAsync("", embed: $"**Wiadomość powitalna pw:**\n\n{config?.WelcomeMessagePW ?? "off"}".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (messsage.Length > 2000)
                {
                    await SafeReplyAsync("", embed: ConfigFormat.TooLong(messsage.Length).ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                config.WelcomeMessagePW = messsage;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: ConfigFormat.GreetingSet("wiadomość powitalną wysyłaną na PW", messsage).ToEmbedMessage(EMType.Success).Build());
        }

        [Command("role", RunMode = RunMode.Async)]
        [Summary("wyświetla role serwera")]
        [Remarks(""), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageRoles)]
        public async Task ShowRolesAsync()
        {
            string tmg = "";
            var msg = new List<String>();
            foreach (var item in Context.Guild.Roles)
            {
                string mg = tmg + $"{item.Mention} `{item.Mention}`\n";
                if ((mg.Length) > 2000)
                {
                    msg.Add(tmg);
                    tmg = "";
                }
                tmg += $"{item.Mention} `{item.Mention}`\n";
            }
            msg.Add(tmg);

            foreach (var content in msg)
                await SafeReplyAsync("", embed: content.ToEmbedMessage(EMType.Bot).Build());
        }

        [Command("clean config")]
        [Summary("przeczyszcza konfigurację serwera z usuniętych ról i kanałów")]
        [Remarks(""), RequireAdminRole]
        public async Task CleanConfigAsync([Summary("id serwera")] ulong guildId = 0)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var guild = Context.Guild;
                if (guildId != 0)
                {
                    guild = Context.Client.GetGuild(guildId);
                    if (guild == null)
                    {
                        await SafeReplyAsync("", embed: $"Nie znaleziono serwera o id `{guildId}`".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    // operacja jest destrukcyjna - na obcym serwerze wymagamy uprawnień administratora
                    var invoker = Context.User as SocketGuildUser;
                    var isAdminThere = invoker != null && (guild.GetUser(invoker.Id)?.GuildPermissions.Administrator ?? false);
                    if (!ModerationGuard.CanCleanGuild(guild.Id, Context.Guild.Id, isAdminThere))
                    {
                        await SafeReplyAsync("", embed: $"{Context.User.Mention} nie masz uprawnień administratora na serwerze `{guild.Name}`.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }

                var config = await db.GetGuildConfigOrCreateAsync(guild.Id, true);
                if (config == null)
                {
                    await SafeReplyAsync("", embed: $"Konfiguracja tego serwera nie istnieje w bazie!".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                int clearedRows = 0;
                foreach (var ch in config.ChannelsWithoutExp.ToList())
                {
                    var channel = guild.GetTextChannel(ch.Channel);
                    if (channel == null)
                    {
                        ++clearedRows;
                        config.ChannelsWithoutExp.Remove(ch);
                    }
                }

                foreach (var ch in config.ChannelsWithoutSupervision.ToList())
                {
                    var channel = guild.GetTextChannel(ch.Channel);
                    if (channel == null)
                    {
                        ++clearedRows;
                        config.ChannelsWithoutSupervision.Remove(ch);
                    }
                }

                foreach (var ch in config.CommandChannels.ToList())
                {
                    var channel = guild.GetTextChannel(ch.Channel);
                    if (channel == null)
                    {
                        ++clearedRows;
                        config.CommandChannels.Remove(ch);
                    }
                }

                foreach (var ch in config.IgnoredChannels.ToList())
                {
                    var channel = guild.GetTextChannel(ch.Channel);
                    if (channel == null)
                    {
                        ++clearedRows;
                        config.IgnoredChannels.Remove(ch);
                    }
                }

                foreach (var ch in config.WaifuConfig.CommandChannels.ToList())
                {
                    var channel = guild.GetTextChannel(ch.Channel);
                    if (channel == null)
                    {
                        ++clearedRows;
                        config.WaifuConfig.CommandChannels.Remove(ch);
                    }
                }

                foreach (var ch in config.WaifuConfig.FightChannels.ToList())
                {
                    var channel = guild.GetTextChannel(ch.Channel);
                    if (channel == null)
                    {
                        ++clearedRows;
                        config.WaifuConfig.FightChannels.Remove(ch);
                    }
                }

                foreach (var rl in config.RolesPerLevel.ToList())
                {
                    var role = guild.GetRole(rl.Role);
                    if (role == null)
                    {
                        ++clearedRows;
                        config.RolesPerLevel.Remove(rl);
                    }
                }

                foreach (var rl in config.SelfRoles.ToList())
                {
                    var role = guild.GetRole(rl.Role);
                    if (role == null)
                    {
                        ++clearedRows;
                        config.SelfRoles.Remove(rl);
                    }
                }

                if (clearedRows < 1)
                {
                    await SafeReplyAsync("", embed: $"Konfiguracja serwera nie wymaga czyszczenia!".ToEmbedMessage(EMType.Info).Build());
                    return;
                }

                await db.SaveChangesAsync();
                QueryCache.ExpireTag(new string[] { CacheTags.Guild(guild.Id) });

                await SafeReplyAsync("", embed: $"Przeczyszczono konfigurację serwera: **{guild.Name}**.\n\nZostało skasowanych **{clearedRows}** wpisów z bazy.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("config")]
        [Summary("wyświetla konfigurację serwera")]
        [Remarks("mods"), RequireAnyAdminRole]
        public async Task ShowConfigAsync([Summary("typ")][Remainder] Services.ConfigType type = Services.ConfigType.Global)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                if (config == null)
                {
                    config = new Database.Models.Configuration.GuildOptions
                    {
                        SafariLimit = 50,
                        Id = Context.Guild.Id,
                        WaifuConfig = new Database.Models.Configuration.Waifu()
                    };
                    await db.Guilds.AddAsync(config);

                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
                }

                await SafeReplyAsync("", embed: _moderation.GetConfiguration(config, Context, type).WithTitle($"⚙️ Konfiguracja: {Context.Guild.Name}").Build());
            }
        }

        [Command("adminr")]
        [Summary("ustawia rolę administratora")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetAdminRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.AdminRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola administratora.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.AdminRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę administratora.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("sadminr")]
        [Summary("ustawia rolę semi administratora")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetSemiAdminRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.SemiAdminRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola semi administratora.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.SemiAdminRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę semi administratora.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("testr")]
        [Summary("ustawia rolę testera")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetTesterRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.TesterRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola testera.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.TesterRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę testera.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("userr")]
        [Summary("ustawia rolę użytkownika")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetUserRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.UserRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola użytkownika.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.UserRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę użytkownika.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("nitror")]
        [Summary("ustawia rolę nitro")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetNitroRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.NitroRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola nitro.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.NitroRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę nitro.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("muter")]
        [Summary("ustawia rolę wyciszającą użytkownika")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetMuteRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.MuteRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola wyciszająca użytkownika.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.MuteRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę wyciszającą użytkownika.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("mutemodr")]
        [Summary("ustawia rolę wyciszającą moderatora")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetMuteModRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.ModMuteRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola wyciszająca moderatora.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.ModMuteRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę wyciszającą moderatora.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("globalr")]
        [Summary("ustawia rolę globalnych emotek")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetGlobalRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.GlobalEmotesRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola globalnych emotek.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.GlobalEmotesRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę globalnych emotek.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("waifur")]
        [Summary("ustawia rolę waifu")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetWaifuRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuRole == role.Id)
                {
                    await SafeReplyAsync("", embed: $"Rola {role.Mention} już jest ustawiona jako rola waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuRole = role.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę waifu.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("modr")]
        [Summary("ustawia rolę moderatora")]
        [Remarks("34125343243432"), RequireAdminRole]
        public async Task SetModRoleAsync([Summary("id roli")] SocketRole role)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var rol = config.ModeratorRoles.FirstOrDefault(x => x.Role == role.Id);
                if (rol != null)
                {
                    config.ModeratorRoles.Remove(rol);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto {role.Mention} z listy ról moderatorów.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                rol = new Database.Models.Configuration.ModeratorRoles { Role = role.Id };
                config.ModeratorRoles.Add(rol);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę moderatora.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("addur")]
        [Summary("dodaje nową rolę na poziom")]
        [Remarks("34125343243432 130"), RequireAdminRole]
        public async Task SetUselessRoleAsync([Summary("id roli")] SocketRole role, [Summary("poziom")] uint level)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var rol = config.RolesPerLevel.FirstOrDefault(x => x.Role == role.Id);
                if (rol != null)
                {
                    config.RolesPerLevel.Remove(rol);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto {role.Mention} z listy ról na poziom.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                rol = new Database.Models.Configuration.LevelRole { Role = role.Id, Level = level };
                config.RolesPerLevel.Add(rol);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę na poziom `{level}`.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("selfrole")]
        [Summary("dodaje/usuwa rolę do automatycznego zarządzania")]
        [Remarks("34125343243432 newsy"), RequireAnyAdminRole]
        public async Task SetSelfRoleAsync([Summary("id roli")] SocketRole role, [Summary("nazwa")][Remainder] string name = null)
        {
            if (role == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var rol = config.SelfRoles.FirstOrDefault(x => x.Role == role.Id);
                if (rol != null)
                {
                    config.SelfRoles.Remove(rol);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto {role.Mention} z listy ról automatycznego zarządzania.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                if (name == null)
                {
                    await SafeReplyAsync("", embed: "Nie podano nazwy roli.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (ModerationGuard.IsProtectedSelfRole(role.Id, role.Position, role.Permissions, config,
                    Context.Guild?.CurrentUser?.Roles?.OrderByDescending(x => x.Position).FirstOrDefault()?.Position))
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} nie można dodać roli uprzywilejowanej do automatycznego zarządzania.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                rol = new Database.Models.Configuration.SelfRole { Role = role.Id, Name = name };
                config.SelfRoles.Add(rol);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Ustawiono {role.Mention} jako rolę automatycznego zarządzania: `{name}`.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("myland"), RequireAdminRole]
        [Summary("dodaje nową krainę")]
        [Remarks("34125343243432 64325343243432 Kopacze")]
        public async Task AddMyLandRoleAsync([Summary("id roli")] SocketRole manager, [Summary("id roli")] SocketRole underling = null, [Summary("nazwa krainy")][Remainder] string name = null)
        {
            if (manager == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var land = config.Lands.FirstOrDefault(x => x.Manager == manager.Id);
                if (land != null)
                {
                    await SafeReplyAsync("", embed: $"Usunięto {land.Name}.".ToEmbedMessage(EMType.Success).Build());

                    config.Lands.Remove(land);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
                    return;
                }

                if (underling == null)
                {
                    await SafeReplyAsync("", embed: "Nie odnaleziono roli na serwerze.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (string.IsNullOrEmpty(name))
                {
                    await SafeReplyAsync("", embed: "Nazwa nie może być pusta.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (manager.Id == underling.Id)
                {
                    await SafeReplyAsync("", embed: "Rola właściciela nie może być taka sama jak podwładnego.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                land = new Database.Models.Configuration.MyLand
                {
                    Manager = manager.Id,
                    Underling = underling.Id,
                    Name = name
                };

                config.Lands.Add(land);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: $"Dodano {land.Name} z właścicielem {manager.Mention} i podwładnym {underling.Mention}.".ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("logch")]
        [Summary("ustawia kanał logów: usunięte i edytowane wiadomości, kanały głosowe, wejścia i wyjścia z serwera")]
        [Remarks(""), RequireAdminRole]
        public async Task SetLogChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.LogChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał logowania usuniętych wiadomości.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.LogChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał logowania usuniętych wiadomości.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("notifch")]
        [Summary("ustawia kanał powiadomień o karach")]
        [Remarks(""), RequireAdminRole]
        public async Task SetNotifChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.NotificationChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał powiadomień o karach.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.NotificationChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał powiadomień o karach.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("raportch")]
        [Summary("ustawia kanał raportów")]
        [Remarks(""), RequireAdminRole]
        public async Task SetRaportChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.RaportChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał raportów.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.RaportChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał raportów.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("todoch")]
        [Summary("ustawia kanał todo")]
        [Remarks(""), RequireAdminRole]
        public async Task SetTodoChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.ToDoChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał todo.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.ToDoChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał todo.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("nsfwch")]
        [Summary("ustawia kanał nsfw")]
        [Remarks(""), RequireAdminRole]
        public async Task SetNsfwChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.NsfwChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał nsfw.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.NsfwChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał nsfw.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("tfightch")]
        [Summary("ustawia śmieciowy kanał walk waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetTrashFightWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                if (config.WaifuConfig.TrashFightChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał śmieciowy walk waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuConfig.TrashFightChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał śmieciowy walk waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("tcmdch")]
        [Summary("ustawia śmieciowy kanał poleceń waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetTrashCmdWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                if (config.WaifuConfig.TrashCommandsChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał śmieciowy poleceń waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuConfig.TrashCommandsChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał śmieciowy poleceń waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("tsafarich")]
        [Summary("ustawia śmieciowy kanał polowań waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetTrashSpawnWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                if (config.WaifuConfig.TrashSpawnChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał śmieciowy polowań waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuConfig.TrashSpawnChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał śmieciowy polowań waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("marketch")]
        [Summary("ustawia kanał rynku waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetMarketWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                if (config.WaifuConfig.MarketChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał rynku waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuConfig.MarketChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał rynku waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("duelch")]
        [Summary("ustawia kanał pojedynków waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetDuelWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                if (config.WaifuConfig.DuelChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał pojedynków waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuConfig.DuelChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał pojedynków waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("spawnch")]
        [Summary("ustawia kanał safari waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetSafariWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                if (config.WaifuConfig.SpawnChannel == Context.Channel.Id)
                {
                    await SafeReplyAsync("", embed: $"Kanał <#{Context.Channel.Id}> już jest ustawiony jako kanał safari waifu.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                config.WaifuConfig.SpawnChannel = Context.Channel.Id;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał safari waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("fightch")]
        [Summary("ustawia kanał walk waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetFightWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                var chan = config.WaifuConfig.FightChannels.FirstOrDefault(x => x.Channel == Context.Channel.Id);
                if (chan != null)
                {
                    config.WaifuConfig.FightChannels.Remove(chan);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto <#{Context.Channel.Id}> z listy kanałów walk waifu.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                chan = new Database.Models.Configuration.WaifuFightChannel { Channel = Context.Channel.Id };
                config.WaifuConfig.FightChannels.Add(chan);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał walk waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("wcmdch")]
        [Summary("ustawia kanał poleceń waifu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetCmdWaifuChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);
                if (config.WaifuConfig == null)
                    config.WaifuConfig = new Database.Models.Configuration.Waifu();

                var chan = config.WaifuConfig.CommandChannels.FirstOrDefault(x => x.Channel == Context.Channel.Id);
                if (chan != null)
                {
                    config.WaifuConfig.CommandChannels.Remove(chan);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto <#{Context.Channel.Id}> z listy kanałów poleceń waifu.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                chan = new Database.Models.Configuration.WaifuCommandChannel { Channel = Context.Channel.Id };
                config.WaifuConfig.CommandChannels.Add(chan);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał poleceń waifu.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("cmdch")]
        [Summary("ustawia kanał poleceń")]
        [Remarks(""), RequireAdminRole]
        public async Task SetCmdChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var chan = config.CommandChannels.FirstOrDefault(x => x.Channel == Context.Channel.Id);
                if (chan != null)
                {
                    config.CommandChannels.Remove(chan);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto <#{Context.Channel.Id}> z listy kanałów poleceń.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                chan = new Database.Models.Configuration.CommandChannel { Channel = Context.Channel.Id };
                config.CommandChannels.Add(chan);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał poleceń.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("chinfo", RunMode = RunMode.Async)]
        [Summary("wyświetla informacje o kanale")]
        [Remarks(""), RequireAnyAdminOrModRole]
        public async Task ShowChannelInfoAsync(ulong channelId = 0)
        {
            channelId = channelId == 0 ? Context.Channel.Id : channelId;
            var channelInfo = Context.Guild.GetChannel(channelId);
            if (channelInfo is null)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono kanału: `{channelId}`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            ulong parentId = 0;
            if (channelInfo is SocketThreadChannel stc)
            {
                parentId = stc.CategoryId ?? 0;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var isIgnored = config.IgnoredChannels.Any(x => x.Channel == channelId);
                var isNoExp = config.ChannelsWithoutExp.Any(x => x.Channel == channelId);
                var parentIsIgnored = config.IgnoredChannels.Any(x => x.Channel == parentId);
                var parentIssNoExp = config.ChannelsWithoutExp.Any(x => x.Channel == parentId);

                await SafeReplyAsync("", embed: ConfigFormat.ChannelInfo(isIgnored, isNoExp, parentId != 0, parentIsIgnored, parentIssNoExp)
                    .ToEmbedMessage(EMType.Info).WithTitle($"ℹ️ #{channelInfo.Name}").Build());
            }
        }

        [Command("ignch")]
        [Summary("ustawia kanał jako ignorowany")]
        [Remarks(""), RequireAdminRole]
        public async Task SetIgnoredChannelAsync(ulong channelId = 0)
        {
            channelId = channelId == 0 ? Context.Channel.Id : channelId;
            var channelInfo = Context.Guild.GetChannel(channelId);
            if (channelInfo is null)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono kanału: `{channelId}`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var chan = config.IgnoredChannels.FirstOrDefault(x => x.Channel == channelId);
                if (chan != null)
                {
                    config.IgnoredChannels.Remove(chan);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto <#{channelInfo.Id}> z listy kanałów ignorowanych.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                chan = new Database.Models.Configuration.WithoutMsgCntChannel { Channel = channelId };
                config.IgnoredChannels.Add(chan);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{channelInfo.Id}> jako kanał ignorowany.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("noexpch")]
        [Summary("ustawia kanał bez punktów doświadczenia")]
        [Remarks(""), RequireAdminRole]
        public async Task SetNonExpChannelAsync(ulong channelId = 0)
        {
            channelId = channelId == 0 ? Context.Channel.Id : channelId;
            var channelInfo = Context.Guild.GetChannel(channelId);
            if (channelInfo is null)
            {
                await SafeReplyAsync("", embed: $"Nie odnaleziono kanału: `{channelId}`.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var chan = config.ChannelsWithoutExp.FirstOrDefault(x => x.Channel == channelId);
                if (chan != null)
                {
                    config.ChannelsWithoutExp.Remove(chan);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto <#{channelInfo.Id}> z listy kanałów bez doświadczenia.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                chan = new Database.Models.Configuration.WithoutExpChannel { Channel = channelId };
                config.ChannelsWithoutExp.Add(chan);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{channelInfo.Id}> jako kanał bez doświadczenia.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("nosupch")]
        [Summary("ustawia kanał bez nadzoru")]
        [Remarks(""), RequireAdminRole]
        public async Task SetNonSupChannelAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var chan = config.ChannelsWithoutSupervision.FirstOrDefault(x => x.Channel == Context.Channel.Id);
                if (chan != null)
                {
                    config.ChannelsWithoutSupervision.Remove(chan);
                    await db.SaveChangesAsync();

                    QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                    await SafeReplyAsync("", embed: $"Usunięto <#{Context.Channel.Id}> z listy kanałów bez nadzoru.".ToEmbedMessage(EMType.Success).Build());
                    return;
                }

                chan = new Database.Models.Configuration.WithoutSupervisionChannel { Channel = Context.Channel.Id };
                config.ChannelsWithoutSupervision.Add(chan);
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });
            }

            await SafeReplyAsync("", embed: $"Ustawiono <#{Context.Channel.Id}> jako kanał bez nadzoru.".ToEmbedMessage(EMType.Success).Build());
        }

        [Command("alwaysban")]
        [Alias("banch")]
        [Summary("ustawia kanał always-ban (banuje, a modów/adminów tylko wycisza); 0 wyłącza")]
        [Remarks("0 | 123456789012345678 | (puste = ten kanał)"), RequireAdminRole]
        public async Task SetAlwaysBanChannelAsync([Remainder] string arg = null)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                if (!string.IsNullOrWhiteSpace(arg))
                {
                    var text = arg.Trim();
                    if (text == "0" || text.Equals("off", StringComparison.OrdinalIgnoreCase) || text.Equals("wyłącz", StringComparison.OrdinalIgnoreCase))
                    {
                        config.AlwaysBanChannel = 0;
                    }
                    else if (ulong.TryParse(text, out var channelId))
                    {
                        config.AlwaysBanChannel = channelId;
                    }
                    else
                    {
                        await SafeReplyAsync("", embed: "Podaj id kanału, 0 aby wyłączyć, albo nic aby ustawić bieżący kanał.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }
                }
                else
                {
                    config.AlwaysBanChannel = config.AlwaysBanChannel == Context.Channel.Id ? 0 : Context.Channel.Id;
                }

                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                var channel = config.AlwaysBanChannel == 0 ? null : Context.Guild.GetTextChannel(config.AlwaysBanChannel);
                var desc = config.AlwaysBanChannel == 0
                    ? "Always-ban został wyłączony."
                    : $"Always-ban ustawiony na {channel?.Mention ?? $"`{config.AlwaysBanChannel}`"}.";

                await SafeReplyAsync("", embed: desc.ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("todo", RunMode = RunMode.Async)]
        [Summary("dodaje wiadomość do todo")]
        [Remarks("2342123444212"), RequireAnyAdminOrModRole]
        public async Task MarkAsTodoAsync([Summary("id wiadomości")] ulong messageId = 0, [Summary("nazwa serwera")] string serverName = null)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var guild = Context.Guild;
                if (messageId == 0 && Context.Message.Reference != null && Context.Message.Reference.MessageId.IsSpecified)
                {
                    messageId = Context.Message.Reference.MessageId.Value;
                }

                if (messageId == 0)
                {
                    await SafeReplyAsync("", embed: "Należy podać id wiadomości.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                if (serverName != null)
                {
                    var customGuild = Context.Client.Guilds.FirstOrDefault(x => x.Name.Equals(serverName, StringComparison.CurrentCultureIgnoreCase));
                    if (customGuild == null)
                    {
                        await SafeReplyAsync("", embed: "Nie odnaleziono serwera.".ToEmbedMessage(EMType.Bot).Build());
                        return;
                    }

                    var thisUser = customGuild.Users.FirstOrDefault(x => x.Id == Context.User.Id);
                    if (thisUser == null)
                    {
                        await SafeReplyAsync("", embed: "Nie znajdujesz się na docelowym serwerze.".ToEmbedMessage(EMType.Bot).Build());
                        return;
                    }

                    if (!thisUser.GuildPermissions.Administrator)
                    {
                        await SafeReplyAsync("", embed: "Nie posiadasz wystarczających uprawnień na docelowym serwerze.".ToEmbedMessage(EMType.Bot).Build());
                        return;
                    }

                    guild = customGuild;
                }

                var config = await db.GetCachedGuildFullConfigAsync(guild.Id);
                if (config == null)
                {
                    await SafeReplyAsync("", embed: "Serwer nie jest poprawnie skonfigurowany.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var todoChannel = guild.GetTextChannel(config.ToDoChannel);
                if (todoChannel == null)
                {
                    await SafeReplyAsync("", embed: "Kanał todo nie jest ustawiony.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var message = await Context.Channel.GetMessageAsync(messageId);
                if (message == null)
                {
                    await SafeReplyAsync("", embed: "Wiadomość nie istnieje!\nPamiętaj, że polecenie musi zostać użyte w tym samym kanale, gdzie znajduje się wiadomość!".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                await SafeAddReactionToMsg(Context.Message, new Emoji("👌"));
                await todoChannel.SendMessageWithRetryAsync("", embed: _moderation.BuildTodo(message, Context.User as SocketGuildUser, guild.Id, DateTimeOffset.Now));
            }
        }

        [Command("quote", RunMode = RunMode.Async)]
        [Summary("cytuje wiadomość i wysyła na podany kanał")]
        [Remarks("2342123444212 2342123444212"), RequireAnyAdminOrModRole]
        public async Task QuoteAndSendAsync([Summary("id wiadomości")] ulong messageId, [Summary("id kanału na serwerze")] ulong channelId)
        {
            var channel2Send = Context.Guild.GetTextChannel(channelId);
            if (channel2Send == null)
            {
                await SafeReplyAsync("", embed: "Nie odnaleziono kanału.\nPamiętaj, że kanał musi znajdować się na tym samym serwerze.".ToEmbedMessage(EMType.Bot).Build());
                return;
            }

            var message = await Context.Channel.GetMessageAsync(messageId);
            if (message == null)
            {
                await SafeReplyAsync("", embed: "Wiadomość nie istnieje!\nPamiętaj, że polecenie musi zostać użyte w tym samym kanale, gdzie znajduje się wiadomość!".ToEmbedMessage(EMType.Bot).Build());
                return;
            }

            await SafeAddReactionToMsg(Context.Message, new Emoji("👌"));
            await channel2Send.SendMessageWithRetryAsync("", embed: _moderation.BuildQuote(message, Context.User as SocketGuildUser));
        }

        [Command("tchaos")]
        [Summary("włącz/wyłącz tryb siania chaosu")]
        [Remarks(""), RequireAdminRole]
        public async Task SetToggleChaosModeAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                config.ChaosMode = !config.ChaosMode;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: ConfigFormat.Toggle("Tryb siania chaosu", config.ChaosMode).ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("tsup")]
        [Summary("włącza lub wyłącza tryb nadzoru")]
        [Remarks(""), RequireAdminRole]
        public async Task SetToggleSupervisionModeAsync()
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                config.Supervision = !config.Supervision;
                await db.SaveChangesAsync();

                QueryCache.ExpireTag(new string[] { CacheTags.Guild(Context.Guild.Id) });

                await SafeReplyAsync("", embed: ConfigFormat.Toggle("Tryb nadzoru", config.Supervision).ToEmbedMessage(EMType.Success).Build());
            }
        }

        [Command("check")]
        [Summary("sprawdza użytkownika")]
        [Remarks("Karna"), RequireAnyAdminOrModRole]
        public async Task CheckUserAsync([Summary("użytkownik")] SocketGuildUser user)
        {
            const string globals = "Globalne emotki", color = "Kolor", rainbow = "Tęczowy kolor";
            string report = ConfigFormat.CheckLine(globals, ConfigFormat.CheckState.Ok) + "\n";
            using (var db = new Database.DatabaseContext(Config))
            {
                var guildConfig = await db.GetCachedGuildFullConfigAsync(user.Guild.Id);
                if (guildConfig == null)
                {
                    await SafeReplyAsync("", embed: $"{Context.User.Mention} serwer nie jest skonfigurowany.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var duser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);
                var globalRole = user.Guild.GetRole(guildConfig.GlobalEmotesRole);
                if (globalRole != null)
                {
                    if (user.Roles.Contains(globalRole))
                    {
                        var sub = duser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Globals && x.Guild == user.Guild.Id);
                        if (sub == null)
                        {
                            report = ConfigFormat.CheckLine(globals, ConfigFormat.CheckState.Unpaid) + "\n";
                            await user.RemoveRoleAsync(globalRole);
                        }
                        else if (!sub.IsActive(_time.Now()))
                        {
                            report = ConfigFormat.CheckLine(globals, ConfigFormat.CheckState.Expired) + "\n";
                            await user.RemoveRoleAsync(globalRole);
                        }
                    }
                }

                string kolorRep = ConfigFormat.CheckLine(color, ConfigFormat.CheckState.Ok) + "\n";
                var colorRoles = (IEnumerable<uint>)Enum.GetValues(typeof(FColor));
                if (user.Roles.Any(x => colorRoles.Any(c => c.ToString() == x.Name)))
                {
                    var sub = duser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.Color && x.Guild == user.Guild.Id);
                    if (sub == null)
                    {
                        kolorRep = ConfigFormat.CheckLine(color, ConfigFormat.CheckState.Unpaid) + "\n";
                        await _profile.RomoveUserColorAsync(user);
                    }
                    else if (!sub.IsActive(_time.Now()))
                    {
                        kolorRep = ConfigFormat.CheckLine(color, ConfigFormat.CheckState.Expired) + "\n";
                        await _profile.RomoveUserColorAsync(user);
                    }
                }
                report += kolorRep;

                string rkolorRep = ConfigFormat.CheckLine(rainbow, ConfigFormat.CheckState.Ok) + "\n";
                if (user.Roles.Any(x => x.Name.StartsWith(_profile.GetRainbowColorNameStart())))
                {
                    var sub = duser.TimeStatuses.FirstOrDefault(x => x.Type == StatusType.RainbowColor && x.Guild == user.Guild.Id);
                    if (sub == null)
                    {
                        rkolorRep = ConfigFormat.CheckLine(rainbow, ConfigFormat.CheckState.Unpaid) + "\n";
                        await _profile.RemoveUserRainbowColorAsync(user, _profile.GetRainbowColorNameStart());
                    }
                    else if (!sub.IsActive(_time.Now()))
                    {
                        rkolorRep = ConfigFormat.CheckLine(rainbow, ConfigFormat.CheckState.Expired) + "\n";
                        await _profile.RemoveUserRainbowColorAsync(user, _profile.GetRainbowColorNameStart());
                    }
                }
                report += rkolorRep;

                string nickRep = "✅ **Nick:** w porządku";
                if (guildConfig.UserRole != 0)
                {
                    var userRole = user.Guild.GetRole(guildConfig.UserRole);
                    if (userRole != null)
                    {
                        if (user.Roles.Contains(userRole))
                        {
                            var realNick = (user.Nickname ?? user.GlobalName) ?? user.Username;
                            try
                            {
                                if (duser.Shinden != 0)
                                {
                                    var res = await _shClient.User.GetAsync(duser.Shinden);
                                    if (res.IsSuccessStatusCode())
                                    {
                                        if (res.Body.Name != realNick)
                                            nickRep = $"❗ **Nick:** inny niż na Shindenie: {res.Body.Name}";
                                    }
                                    else nickRep = $"❗ **Nick:** nie udało się pobrać konta Shinden {duser.Shinden}";
                                }
                                else
                                {
                                    var res = await _shClient.Search.UserAsync(realNick);
                                    if (res.IsSuccessStatusCode())
                                    {
                                        if (!res.Body.Any(x => x.Name.Equals(realNick, StringComparison.Ordinal)))
                                            nickRep = "⚠ **Nick:** brak konta Shinden o takim nicku";
                                    }
                                    else nickRep = "⚠ **Nick:** nie udało się wyszukać konta Shinden";
                                }
                            }
                            catch (Exception)
                            {
                                nickRep = "❔ **Nick:** brak połączenia z Shindenem";
                            }
                        }
                    }
                }
                report += nickRep;
            }

            await SafeReplyAsync("", embed: report.ToEmbedMessage(EMType.Bot).WithTitle("🔍 Sprawdzenie gracza").WithAuthor(new EmbedAuthorBuilder().WithUser(user)).Build());
        }

        [Command("loteria", RunMode = RunMode.Async)]
        [Summary("bot losuje osobę spośród tych, co dodali reakcję")]
        [Remarks("5"), RequireAnyAdminOrModRole]
        public async Task GetRandomUserAsync([Summary("długość w minutach")] uint duration)
        {
            var emote = new Emoji("🎰");
            var time = _time.Now().AddMinutes(duration);
            var msg = await SafeReplyAsync("", embed: $"Zareaguj {emote}, aby wziąć udział. Koniec {time.ToRemTime()}.".ToEmbedMessage(EMType.Bot).WithTitle("🎰 Loteria").Build());

            await msg.AddReactionWithRetryAsync(emote);
            await Task.Delay(TimeSpan.FromMinutes(duration));
            await msg.RemoveReactionAsync(emote, Context.Client.CurrentUser);

            var reactions = (await msg.GetReactionUsersAsync(emote, 300).FlattenAsync()).ToList();
            if (reactions.Count < 1)
            {
                await SafeReplyAsync("", embed: new EmbedBuilder().WithTitle("🎰 Loteria bez zwycięzcy").WithDescription("Nikt nie wziął udziału.")
                    .WithColor(Debug.LotteryNoWinnerColor).Build());
                return;
            }

            var winner = Services.Fun.GetOneRandomFrom(reactions);
            await msg.DeleteAsync();

            await SafeReplyAsync("", embed: new EmbedBuilder().WithTitle("🎉 Loteria rozstrzygnięta").WithDescription($"Wygrywa {winner.Mention}!")
                .WithColor(Debug.LotteryWinColor).Build());

            if (Services.Fun.TakeATry(LotteryMuteChance))
                await MuteAfterLotteryAsync(new[] { Context.User.Id, winner.Id }.Distinct());
        }

        internal const double LotteryMuteChance = 25d;
        internal const int LotteryMuteMinHours = 12;
        internal const int LotteryMuteMaxHours = 36;

        internal static long RollLotteryMuteHours() => Services.Fun.GetRandomValueInclusive(LotteryMuteMinHours, LotteryMuteMaxHours);

        private async Task MuteAfterLotteryAsync(IEnumerable<ulong> userIds)
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                var muteRole = config == null ? null : Context.Guild.GetRole(config.MuteRole);
                if (muteRole == null)
                    return;

                var notifChannel = Context.Guild.GetTextChannel(config.NotificationChannel);
                var userRole = Context.Guild.GetRole(config.UserRole);

                foreach (var id in userIds)
                {
                    var user = Context.Guild.GetUser(id);
                    if (user == null || user.IsBot || user.Roles.Contains(muteRole))
                        continue;

                    var info = await _moderation.MuteUserAsync(user, muteRole, null, userRole, db, RollLotteryMuteHours(), "pech na loterii");
                    await _moderation.NotifyAboutPenaltyAsync(user, notifChannel, info, Moderator.AutoAuthor);

                    await SafeReplyAsync("", embed: $"{user.Mention} został {PenaltyFormat.Applied(info)}.".ToEmbedMessage(EMType.Success)
                        .WithImageUrl(Services.Fun.GetRandomMuteReactionGif()).Build());
                }
            }
        }

        [Command("pary", RunMode = RunMode.Async)]
        [Summary("bot losuje pary liczb")]
        [Remarks("5"), RequireAnyAdminOrModRole]
        public async Task GetRandomPairsAsync([Summary("liczba par")] uint count)
        {
            if (count > 300)
                count = 300;

            var pairs = new List<Tuple<int, int>>();
            var total = Enumerable.Range(1, (int)count * 2).ToList();

            while (total.Count > 0)
            {
                var first = Services.Fun.GetOneRandomFrom(total);
                total.Remove(first);

                var second = Services.Fun.GetOneRandomFrom(total);
                total.Remove(second);

                pairs.Add(new Tuple<int, int>(first, second));
            }

            await SafeReplyAsync("", embed: $"**Pary**:\n\n{string.Join("\n", pairs.Select(x => $"{x.Item1} - {x.Item2}"))}".TrimToLength().ToEmbedMessage(EMType.Success).Build());
        }

        [Command("pozycja gracza", RunMode = RunMode.Async)]
        [Summary("bot losuje liczbę dla gracza")]
        [Remarks("kokosek dzida"), RequireAnyAdminOrModRole]
        public async Task AssingNumberToUsersAsync([Summary("nazwy graczy")] params string[] players)
        {
            var numbers = Enumerable.Range(1, players.Count()).ToList();
            var pairs = new List<Tuple<string, int>>();
            var playerList = players.ToList();

            while (playerList.Count > 0)
            {
                var player = Services.Fun.GetOneRandomFrom(playerList);
                playerList.Remove(player);

                var number = Services.Fun.GetOneRandomFrom(numbers);
                numbers.Remove(number);

                pairs.Add(new Tuple<string, int>(player, number));
            }

            await SafeReplyAsync("", embed: $"**Numerki**:\n\n{string.Join("\n", pairs.Select(x => $"{x.Item1} - {x.Item2}"))}".TrimToLength().ToEmbedMessage(EMType.Success).Build());
        }

        [Command("raport")]
        [Alias("report")]
        [Summary("rozwiązuje raport o podanym id (albo ten, na który odpowiadasz, wtedy bez id), niepodanie czasu odrzuca go, podanie czasu 0 ostrzega użytkownika")]
        [Remarks("2342123444212 4 kara dla Ciebie"), RequireAnyAdminRole, RequireReply(false), Priority(1)]
        public async Task ResolveReportAsync([Summary("id raportu")] ulong rId, [Summary("długość wyciszenia w h")] long duration = -1, [Summary("powód")][Remainder] string reason = "z raportu")
        {
            using (var db = new Database.DatabaseContext(Config))
            {
                var config = await db.GetGuildConfigOrCreateAsync(Context.Guild.Id);

                var raport = config.Raports.FirstOrDefault(x => x.Message == rId);
                if (raport == null)
                {
                    await SafeReplyAsync("", embed: $"Taki raport nie istnieje.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var notifChannel = Context.Guild.GetTextChannel(config.NotificationChannel);
                var reportChannel = Context.Guild.GetTextChannel(config.RaportChannel);
                var userRole = Context.Guild.GetRole(config.UserRole);
                var muteRole = Context.Guild.GetRole(config.MuteRole);

                if (muteRole == null)
                {
                    await SafeReplyAsync("", embed: "Rola wyciszająca nie jest ustawiona.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                if (reportChannel == null)
                {
                    await SafeReplyAsync("", embed: "Kanał raportów nie jest ustawiony.".ToEmbedMessage(EMType.Bot).Build());
                    return;
                }

                var reportMsg = await reportChannel.GetMessageAsync(raport.Message);
                var moderator = (Context.User as SocketGuildUser)?.GetUserNickInGuild() ?? Context.User.Username;

                EmbedBuilder report = null;
                try
                {
                    report = reportMsg?.Embeds?.FirstOrDefault()?.ToEmbedBuilder();
                }
                catch (Exception ex)
                {
                    Logger?.LogError($"Mod: report edit {raport.Id}: {ex.Message}");
                }

                if (duration == -1)
                {
                    if (report != null)
                        await SafeReplyAsync("", embed: ReportFormat.Resolve(report, false, "odrzucone", moderator).Build());

                    if (reportMsg != null)
                        await reportMsg.DeleteAsync();

                    config.Raports.Remove(raport);
                    await db.SaveChangesAsync();
                    return;
                }
                if (duration < 0) return;

                bool warning = duration == 0;
                if (reason == "z raportu" && report != null)
                    reason = ReportFormat.GetReason(report) ?? reason;

                if (reportMsg != null)
                    await reportMsg.DeleteAsync();

                config.Raports.Remove(raport);
                await db.SaveChangesAsync();

                // the report is already removed, so its copy goes out even when the penalty fails
                string decision = null;
                try
                {
                    var user = Context.Guild.GetUser(raport.User);
                    if (user == null)
                    {
                        decision = "brak, gracza nie ma na serwerze";
                        await SafeReplyAsync("", embed: $"Użytkownika nie ma na serwerze.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    if (user.Roles.Contains(muteRole) && !warning)
                    {
                        decision = "brak, gracz już jest wyciszony";
                        await SafeReplyAsync("", embed: $"{user.Mention} już jest wyciszony.".ToEmbedMessage(EMType.Error).Build());
                        return;
                    }

                    string byWho = moderator;
                    string warningText = null;

                    if (warning)
                    {
                        var dbUser = await db.GetUserOrCreateSimpleAsync(user.Id, _time);

                        ++dbUser.Warnings;
                        warningText = $"ostrzeżenie ({dbUser.Warnings}.)";

                        var alreadyMuted = user.Roles.Contains(muteRole);
                        if (dbUser.Warnings < 3 || alreadyMuted)
                        {
                            await db.SaveChangesAsync();
                            decision = alreadyMuted ? $"{warningText}, gracz już jest wyciszony" : warningText;
                            await _moderation.NotifyUserAsync(user, reason, dbUser.Warnings);

                            if (alreadyMuted)
                                await SafeReplyAsync("", embed: $"{user.Mention} już jest wyciszony, dodano tylko ostrzeżenie ({dbUser.Warnings}).".ToEmbedMessage(EMType.Bot).Build());
                            return;
                        }

                        var multiplier = 1;
                        if (dbUser.Warnings > 15)
                        {
                            multiplier = 30;
                        }
                        else if (dbUser.Warnings > 10)
                        {
                            multiplier = 10;
                        }
                        else if (dbUser.Warnings > 5)
                        {
                            multiplier = 2;
                        }

                        byWho = Moderator.AutoAuthor;
                        duration = 24 * multiplier;
                        reason = $"przekroczono maksymalną liczbę ostrzeżeń ({dbUser.Warnings})";
                    }

                    var info = await _moderation.MuteUserAsync(user, muteRole, null, userRole, db, duration, reason);
                    var mute = $"wyciszenie na {PenaltyFormat.Duration(info.Info.DurationInHours)}";
                    decision = warningText == null ? mute : $"{warningText} i {mute}";
                    await _moderation.NotifyAboutPenaltyAsync(user, notifChannel, info, byWho);

                    await SafeReplyAsync("", embed: $"{user.Mention} został {PenaltyFormat.Applied(info)}.".ToEmbedMessage(EMType.Success).Build());
                }
                finally
                {
                    if (report != null)
                        await SafeReplyAsync("", embed: ReportFormat.Resolve(report, true, decision ?? "błąd, kara nie została nałożona", moderator).Build());
                }
            }
        }

        [Command("raport")]
        [Alias("report")]
        [Summary("rozwiązuje raport, na który odpowiadasz, niepodanie czasu odrzuca go, podanie czasu 0 ostrzega użytkownika")]
        [Remarks("4 kara dla Ciebie"), RequireAnyAdminRole, RequireReply, Priority(1)]
        public async Task ResolveRepliedReportAsync([Summary("długość wyciszenia w h")] long duration = -1, [Summary("powód")][Remainder] string reason = "z raportu")
        {
            if (duration > uint.MaxValue)
            {
                await SafeReplyAsync("", embed: "Odpowiadając na raport, nie podawaj jego id.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            await ResolveReportAsync(Context.Message.Reference.MessageId.Value, duration, reason);
        }

        [Command("scamhash")]
        [Summary("wyświetla liczbę zapisanych sygnatur scamowych obrazków")]
        [Remarks(""), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task ShowScamHashesAsync()
        {
            await SafeReplyAsync("", embed: $"Zapisanych sygnatur scamowych obrazków: **{_scamImages.SignatureCount}**.".ToEmbedMessage(EMType.Bot).Build());
        }

        [Command("scamhash add")]
        [Alias("scamhash dodaj")]
        [Summary("dodaje podany hash albo sygnatury scamowych obrazków z załącznika lub z wiadomości, na którą odpowiadasz")]
        [Remarks("a1b2c3d4e5f60718"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task AddScamHashAsync([Summary("hash (16 znaków hex, opcjonalny)")] string hash = null)
        {
            if (hash != null)
            {
                if (!Services.ScamImages.ScamImageStore.TryParseHash(hash, out var parsed))
                {
                    await SafeReplyAsync("", embed: "Nieprawidłowy hash. Podaj 16 znaków hex.".ToEmbedMessage(EMType.Error).Build());
                    return;
                }

                var addedHash = _scamImages.Store.Add(parsed);
                await SafeReplyAsync("", embed: (addedHash ? "Dodano sygnaturę scamowego obrazka." : "Taka sygnatura jest już zapisana.").ToEmbedMessage(addedHash ? EMType.Success : EMType.Info).Build());
                return;
            }

            IReadOnlyCollection<IAttachment> attachments = Context.Message.Attachments;
            if (attachments.Count == 0 && (Context.Message.Reference?.MessageId.IsSpecified ?? false))
            {
                var referenced = await Context.Channel.GetMessageAsync(Context.Message.Reference.MessageId.Value);
                if (referenced != null)
                    attachments = referenced.Attachments;
            }

            var images = attachments.Where(x => x != null &&
                _scamImageExtensions.Any(e => x.Filename.EndsWith(e, StringComparison.OrdinalIgnoreCase))).ToList();
            if (images.Count == 0)
            {
                await SafeReplyAsync("", embed: "Podaj hash (16 znaków hex), dołącz obrazek jako załącznik albo odpowiedz na wiadomość z obrazkami.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var added = await _scamImages.AddFromAttachmentsAsync(images);
            await SafeReplyAsync("", embed: $"Dodano **{added}** {Polish.Plural(added, "nową sygnaturę", "nowe sygnatury", "nowych sygnatur")} scamowych obrazków.".ToEmbedMessage(added > 0 ? EMType.Success : EMType.Info).Build());
        }

        [Command("scamhash remove")]
        [Alias("scamhash usun")]
        [Summary("usuwa sygnaturę scamowego obrazka")]
        [Remarks("a1b2c3d4e5f60718"), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task RemoveScamHashAsync([Summary("hash (16 znaków hex)")] string hash)
        {
            if (!Services.ScamImages.ScamImageStore.TryParseHash(hash, out var parsed))
            {
                await SafeReplyAsync("", embed: "Nieprawidłowy hash. Podaj 16 znaków hex.".ToEmbedMessage(EMType.Error).Build());
                return;
            }

            var removed = _scamImages.Remove(parsed);
            if (removed)
                await SafeReplyAsync("", embed: "Usunięto sygnaturę.".ToEmbedMessage(EMType.Success).Build());
            else
                await SafeReplyAsync("", embed: "Nie znaleziono takiej sygnatury.".ToEmbedMessage(EMType.Info).Build());
        }

        [Command("scamhash list")]
        [Alias("scamhash lista")]
        [Summary("wyświetla zapisane sygnatury scamowych obrazków")]
        [Remarks(""), RequireAnyAdminRoleOrChannelPermission(ChannelPermission.ManageMessages)]
        public async Task ListScamHashesAsync()
        {
            var hashes = _scamImages.Store.Snapshot();
            if (hashes.Length == 0)
            {
                await SafeReplyAsync("", embed: "Brak zapisanych sygnatur.".ToEmbedMessage(EMType.Info).Build());
                return;
            }

            var text = string.Join("\n", hashes.Take(50).Select(Services.ScamImages.ScamImageStore.FormatHash));
            var more = hashes.Length > 50 ? $"\n... i {hashes.Length - 50} więcej." : "";
            await SafeReplyAsync("", embed: $"**Sygnatury ({hashes.Length}):**\n{text}{more}".ToEmbedMessage(EMType.Bot).Build());
        }

        [Command("pomoc", RunMode = RunMode.Async)]
        [Alias("help", "h")]
        [Summary("wypisuje polecenia")]
        [Remarks("kasuj"), RequireAnyAdminOrModRole]
        public async Task SendHelpAsync([Summary("nazwa polecenia")][Remainder] string command = null)
        {
            if (command != null)
            {
                try
                {
                    string prefix = _config.Get().Prefix;
                    if (Context.Guild != null)
                    {
                        using (var db = new Database.DatabaseContext(_config))
                        {
                            var gConfig = await db.GetCachedGuildFullConfigAsync(Context.Guild.Id);
                            if (gConfig?.Prefix != null) prefix = gConfig.Prefix;
                        }
                    }

                    await SafeReplyAsync("", embed: _helper.GiveHelpAboutPrivateCmd("Moderacja", command, prefix));
                }
                catch (Exception ex)
                {
                    await SafeReplyAsync("", embed: ex.Message.ToEmbedMessage(EMType.Error).Build());
                }

                return;
            }

            await SafeReplyAsync(_helper.GivePrivateHelp("Moderacja"));
        }
    }
}
