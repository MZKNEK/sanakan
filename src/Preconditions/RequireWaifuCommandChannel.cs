#pragma warning disable 1591

using Discord;
using Discord.Commands;
using Discord.WebSocket;
using Sanakan.Config;
using Sanakan.Extensions;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Sanakan.Preconditions
{
    public class RequireWaifuCommandChannel : PreconditionAttribute
    {
        public async override Task<PreconditionResult> CheckPermissionsAsync(ICommandContext context, CommandInfo command, IServiceProvider services)
        {
            var user = context.User as SocketGuildUser;
            if (user == null) return PreconditionResult.FromSuccess();

            var config = (IConfig)services.GetService(typeof(IConfig));
            var (allowed, firstChannel) = await CheckAsync(config, context.Guild.Id, context.Channel.Id, user);
            if (allowed) return PreconditionResult.FromSuccess();

            var channel = await context.Guild.GetTextChannelAsync(firstChannel);
            return PreconditionResult.FromError($"To polecenie działa na kanale {channel?.Mention}");
        }

        // for actions started without a command, e.g. reactions under a message
        public static async Task<bool> IsAllowedAsync(IConfig config, IMessageChannel channel, IUser user)
        {
            if (channel is not IGuildChannel guildChannel) return true;

            var guildUser = user as IGuildUser ?? (channel as SocketGuildChannel)?.Guild.GetUser(user.Id);
            return (await CheckAsync(config, guildChannel.GuildId, channel.Id, guildUser)).Allowed;
        }

        private static async Task<(bool Allowed, ulong FirstChannel)> CheckAsync(IConfig config, ulong guildId, ulong channelId, IGuildUser user)
        {
            using (var db = new Database.DatabaseContext(config))
            {
                var gConfig = await db.GetCachedGuildFullConfigAsync(guildId);
                if (gConfig == null) return (true, 0);

                if (!gConfig?.WaifuConfig?.CommandChannels.IsNullOrEmpty() ?? false)
                {
                    if (gConfig.WaifuConfig.CommandChannels.Any(x => x.Channel == channelId))
                        return (true, 0);

                    if (user?.GuildPermissions.Administrator ?? false)
                        return (true, 0);

                    return (false, gConfig.WaifuConfig.CommandChannels.First().Channel);
                }
                return (true, 0);
            }
        }
    }
}
