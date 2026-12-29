#pragma warning disable 1591

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Net;

namespace Sanakan.Extensions
{
    // Discord.NET itself repeats only timeouts, rate limits and 502; sending also fails now and then for other reasons
    public static class DiscordRetry
    {
        public const int MaxAttempts = 3;
        public static TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(75);

        // the error of the last attempt is thrown, as it would be without retrying
        public static async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken token = default)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await action().ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < MaxAttempts && !token.IsCancellationRequested && IsWorthRetrying(ex))
                {
                    await Task.Delay(Delay, token).ConfigureAwait(false);
                }
            }
        }

        public static Task RunAsync(Func<Task> action, CancellationToken token = default)
            => RunAsync(async () => { await action().ConfigureAwait(false); return true; }, token);

        // closed DMs, missing permissions, a deleted message or a wrong request get the same answer every time
        public static bool IsWorthRetrying(Exception ex) => ex switch
        {
            HttpException http => (int)http.HttpCode >= 500,
            ArgumentException or ObjectDisposedException or NullReferenceException => false,
            _ => true,
        };

        public static Task<IUserMessage> SendMessageWithRetryAsync(this IMessageChannel channel, string text = null, bool isTTS = false, Embed embed = null,
            RequestOptions options = null, AllowedMentions allowedMentions = null, MessageReference messageReference = null, MessageComponent components = null)
            => RunAsync(() => channel.SendMessageAsync(text, isTTS, embed, options, allowedMentions, messageReference, components), options?.CancelToken ?? default);

        // Discord.NET closes the stream after sending, so every attempt gets its own copy of the data
        public static async Task<IUserMessage> SendFileWithRetryAsync(this IMessageChannel channel, Stream stream, string fileName, string text = null,
            Embed embed = null, MessageComponent components = null)
        {
            byte[] data;
            using (var copy = new MemoryStream())
            {
                await stream.CopyToAsync(copy).ConfigureAwait(false);
                data = copy.ToArray();
            }
            return await RunAsync(() => channel.SendFileAsync(new MemoryStream(data), fileName, text, embed: embed, components: components)).ConfigureAwait(false);
        }

        public static Task<IUserMessage> SendFileWithRetryAsync(this IMessageChannel channel, string path, string text = null, Embed embed = null,
            MessageComponent components = null)
            => RunAsync(() => channel.SendFileAsync(path, text, embed: embed, components: components));

        public static Task<IDMChannel> CreateDMChannelWithRetryAsync(this IUser user)
            => RunAsync(() => user.CreateDMChannelAsync());

        public static async Task<IUserMessage> SendDMWithRetryAsync(this IUser user, string text = null, Embed embed = null, MessageComponent components = null)
        {
            var dm = await user.CreateDMChannelWithRetryAsync().ConfigureAwait(false);
            return await dm.SendMessageWithRetryAsync(text, embed: embed, components: components).ConfigureAwait(false);
        }

        public static Task AddReactionWithRetryAsync(this IMessage message, IEmote emote)
            => RunAsync(() => message.AddReactionAsync(emote));
    }
}
