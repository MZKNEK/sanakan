using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Moq;
using Sanakan.Extensions;
using Xunit;

namespace Sanakan.Tests
{
    public class DiscordRetryTests
    {
        private static Mock<IMessageChannel> Channel(Func<int, Exception> failure, Action<Stream> onFile = null)
        {
            var calls = 0;
            var channel = new Mock<IMessageChannel>();
            channel.Setup(x => x.SendMessageAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Embed>(), It.IsAny<RequestOptions>(), It.IsAny<AllowedMentions>(),
                    It.IsAny<MessageReference>(), It.IsAny<MessageComponent>(), It.IsAny<ISticker[]>(), It.IsAny<Embed[]>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties>()))
                .Returns(() => failure(++calls) is { } ex ? Task.FromException<IUserMessage>(ex) : Task.FromResult(new Mock<IUserMessage>().Object));
            channel.Setup(x => x.SendFileAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Embed>(), It.IsAny<RequestOptions>(),
                    It.IsAny<bool>(), It.IsAny<AllowedMentions>(), It.IsAny<MessageReference>(), It.IsAny<MessageComponent>(), It.IsAny<ISticker[]>(), It.IsAny<Embed[]>(),
                    It.IsAny<MessageFlags>(), It.IsAny<PollProperties>()))
                .Returns((Stream s, string _, string _, bool _, Embed _, RequestOptions _, bool _, AllowedMentions _, MessageReference _, MessageComponent _,
                    ISticker[] _, Embed[] _, MessageFlags _, PollProperties _) =>
                {
                    onFile?.Invoke(s);
                    // Discord.NET closes the stream it was given
                    s.Dispose();
                    return failure(++calls) is { } ex ? Task.FromException<IUserMessage>(ex) : Task.FromResult(new Mock<IUserMessage>().Object);
                });
            return channel;
        }

        private static int Sends(Mock<IMessageChannel> channel, string method = "SendMessageAsync")
            => System.Linq.Enumerable.Count(channel.Invocations, x => x.Method.Name == method);

        private static HttpException Http(HttpStatusCode code) => new HttpException(code, null);

        [Fact]
        public async Task RepeatsAFailedSend_UntilItGoesThrough()
        {
            var channel = Channel(n => n < 3 ? Http(HttpStatusCode.InternalServerError) : null);
            Assert.NotNull(await channel.Object.SendMessageWithRetryAsync("hej"));
            Assert.Equal(3, Sends(channel));
        }

        [Fact]
        public async Task GivesUpAfterThreeAttempts_WithTheLastError()
        {
            var channel = Channel(n => new IOException($"attempt {n}"));
            var ex = await Assert.ThrowsAsync<IOException>(() => channel.Object.SendMessageWithRetryAsync("hej"));
            Assert.Equal(("attempt 3", 3), (ex.Message, Sends(channel)));
        }

        [Theory]
        [InlineData(HttpStatusCode.Forbidden)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.BadRequest)]
        public async Task DoesNotRepeat_WhatDiscordRefuses(HttpStatusCode code)
        {
            var channel = Channel(_ => Http(code));
            await Assert.ThrowsAsync<HttpException>(() => channel.Object.SendMessageWithRetryAsync("hej"));
            Assert.Equal(1, Sends(channel));
        }

        [Fact]
        public async Task DoesNotRepeat_AfterCancelling()
        {
            using var cancel = new CancellationTokenSource();
            var channel = Channel(_ => { cancel.Cancel(); return new IOException(); });
            await Assert.ThrowsAsync<IOException>(() => channel.Object.SendMessageWithRetryAsync("hej", options: new RequestOptions { CancelToken = cancel.Token }));
            Assert.Equal(1, Sends(channel));
        }

        [Fact]
        public async Task EveryFileAttempt_GetsTheWholeFile()
        {
            var seen = new System.Collections.Generic.List<byte[]>();
            var channel = Channel(n => n < 3 ? Http(HttpStatusCode.ServiceUnavailable) : null, s =>
            {
                using var copy = new MemoryStream();
                s.CopyTo(copy);
                seen.Add(copy.ToArray());
            });

            Assert.NotNull(await channel.Object.SendFileWithRetryAsync(new MemoryStream(new byte[] { 1, 2, 3 }), "a.bin"));
            Assert.Equal(3, seen.Count);
            Assert.All(seen, x => Assert.Equal(new byte[] { 1, 2, 3 }, x));
        }

        [Fact]
        public async Task DirectMessage_RepeatsOpeningTheChannelAndSending()
        {
            var opens = 0;
            var dm = new Mock<IDMChannel>();
            var sends = 0;
            dm.Setup(x => x.SendMessageAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Embed>(), It.IsAny<RequestOptions>(), It.IsAny<AllowedMentions>(),
                    It.IsAny<MessageReference>(), It.IsAny<MessageComponent>(), It.IsAny<ISticker[]>(), It.IsAny<Embed[]>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties>()))
                .Returns(() => ++sends == 1 ? Task.FromException<IUserMessage>(Http(HttpStatusCode.BadGateway)) : Task.FromResult(new Mock<IUserMessage>().Object));
            var user = new Mock<IUser>();
            user.Setup(x => x.CreateDMChannelAsync(It.IsAny<RequestOptions>()))
                .Returns(() => ++opens == 1 ? Task.FromException<IDMChannel>(new TimeoutException()) : Task.FromResult(dm.Object));

            Assert.NotNull(await user.Object.SendDMWithRetryAsync(embed: new EmbedBuilder().WithDescription("x").Build()));
            Assert.Equal((2, 2), (opens, sends));
        }

        [Fact]
        public async Task DirectMessage_ToClosedDms_IsTriedOnce()
        {
            var dm = new Mock<IDMChannel>();
            dm.Setup(x => x.SendMessageAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Embed>(), It.IsAny<RequestOptions>(), It.IsAny<AllowedMentions>(),
                    It.IsAny<MessageReference>(), It.IsAny<MessageComponent>(), It.IsAny<ISticker[]>(), It.IsAny<Embed[]>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties>()))
                .Returns(() => Task.FromException<IUserMessage>(new HttpException(HttpStatusCode.Forbidden, null, DiscordErrorCode.CannotSendMessageToUser)));
            var user = new Mock<IUser>();
            user.Setup(x => x.CreateDMChannelAsync(It.IsAny<RequestOptions>())).ReturnsAsync(dm.Object);

            await Assert.ThrowsAsync<HttpException>(() => user.Object.SendDMWithRetryAsync("hej"));
            Assert.Single(dm.Invocations, x => x.Method.Name == "SendMessageAsync");
        }
    }
}
