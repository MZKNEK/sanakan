using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Moq;
using Sanakan.Extensions;
using Sanakan.Preconditions;
using Xunit;

namespace Artifacts
{
    public class MuteByReplyProbeModule : ModuleBase<ICommandContext>
    {
        [Command("mute"), Summary("MuteAsync"), Priority(1)]
        public Task MuteAsync(IGuildUser user, long duration, [Remainder] string reason = "nie podano") => Task.CompletedTask;

        [Command("mute mod"), Summary("MuteModAsync"), Priority(1)]
        public Task MuteModAsync(IGuildUser user, long duration, [Remainder] string reason = "nie podano") => Task.CompletedTask;

        [Command("mute"), Summary("MuteRepliedAsync"), RequireReply, Priority(1)]
        public Task MuteRepliedAsync(long duration, [Remainder] string reason = "nie podano") => Task.CompletedTask;

        [Command("mute mod"), Summary("MuteRepliedModAsync"), RequireReply, Priority(1)]
        public Task MuteRepliedModAsync(long duration, [Remainder] string reason = "nie podano") => Task.CompletedTask;
    }

    public class MuteByReplyTests
    {
        private const ulong UserId = 123456789012345678;

        private static ICommandContext Context(bool reply)
        {
            var message = new Mock<IUserMessage>();
            message.SetupGet(x => x.Reference).Returns(reply ? new MessageReference(77) : null);

            var user = new Mock<IGuildUser>();
            user.SetupGet(x => x.Id).Returns(UserId);
            user.SetupGet(x => x.Username).Returns("karna");

            var guild = new Mock<IGuild>();
            guild.Setup(x => x.GetUsersAsync(It.IsAny<CacheMode>(), It.IsAny<RequestOptions>()))
                .ReturnsAsync(new[] { user.Object });
            guild.Setup(x => x.GetUserAsync(It.IsAny<ulong>(), It.IsAny<CacheMode>(), It.IsAny<RequestOptions>()))
                .ReturnsAsync((ulong id, CacheMode _, RequestOptions _) => id == UserId ? user.Object : null);

            var channel = new Mock<IMessageChannel>();
            channel.Setup(x => x.GetUsersAsync(It.IsAny<CacheMode>(), It.IsAny<RequestOptions>()))
                .Returns(AsyncEnumerable.Empty<IReadOnlyCollection<IUser>>());

            var context = new Mock<ICommandContext>();
            context.SetupGet(x => x.Message).Returns(message.Object);
            context.SetupGet(x => x.User).Returns(Mock.Of<IUser>());
            context.SetupGet(x => x.Guild).Returns(guild.Object);
            context.SetupGet(x => x.Channel).Returns(channel.Object);
            return context.Object;
        }

        private static async Task<Sanakan.Services.Commands.SearchResult> ResolveAsync(string input, bool reply)
        {
            var service = new CommandService();
            await service.AddModuleAsync<MuteByReplyProbeModule>(null);
            return await service.GetExecutableCommandAsync(Context(reply), input, null);
        }

        [Theory]
        [InlineData("mute 4 spam", "MuteRepliedAsync", 4L, "spam")]
        [InlineData("mute 4", "MuteRepliedAsync", 4L, "nie podano")]
        [InlineData("mute mod 4 spam", "MuteRepliedModAsync", 4L, "spam")]
        [InlineData("mute mod 4", "MuteRepliedModAsync", 4L, "nie podano")]
        public async Task Reply_MutesRepliedUser(string input, string method, long duration, string reason)
        {
            var result = await ResolveAsync(input, reply: true);

            Assert.Equal(method, MethodName(result));
            Assert.Equal(new object[] { duration, reason }, result.Command.Result.ArgValues.Select(x => x.BestMatch).ToArray());
        }

        [Theory]
        [InlineData("mute <@123456789012345678> 4 spam", "MuteAsync")]
        [InlineData("mute mod <@123456789012345678> 4 spam", "MuteModAsync")]
        public async Task Reply_WithMention_MutesMentionedUser(string input, string method)
        {
            var result = await ResolveAsync(input, reply: true);

            Assert.Equal(method, MethodName(result));
            Assert.Equal(UserId, ((IGuildUser)result.Command.Result.ArgValues[0].BestMatch).Id);
        }

        [Theory]
        [InlineData("mute karna 4 spam", "MuteAsync")]
        [InlineData("mute 123456789012345678 4 spam", "MuteAsync")]
        [InlineData("mute mod karna 4 spam", "MuteModAsync")]
        public async Task WithoutReply_MutesGivenUser(string input, string method)
        {
            var result = await ResolveAsync(input, reply: false);

            Assert.Equal(method, MethodName(result));
            Assert.Equal(new object[] { 4L, "spam" }, result.Command.Result.ArgValues.Skip(1).Select(x => x.BestMatch).ToArray());
        }

        [Fact]
        public async Task WithoutReplyOrUser_FailsToParse()
        {
            var result = await ResolveAsync("mute 4 spam", reply: false);

            Assert.Null(result.Command);
            Assert.False(result.Result.IsSuccess);
        }

        [Theory]
        [InlineData("mute 123456789012345678 4 spam")]
        [InlineData("mute 123456789012345678 4")]
        public async Task Reply_WithMemberId_MutesGivenUser(string input)
        {
            var result = await ResolveAsync(input, reply: true);

            Assert.Equal("MuteAsync", MethodName(result));
            Assert.Equal(UserId, ((IGuildUser)result.Command.Result.ArgValues[0].BestMatch).Id);
        }

        [Fact]
        public async Task Reply_WithUnknownId_ReachesTheReplyGuard()
        {
            var result = await ResolveAsync("mute 987654321098765432 4 spam", reply: true);

            Assert.Equal("MuteRepliedAsync", MethodName(result));
            Assert.True((long)result.Command.Result.ArgValues[0].BestMatch > uint.MaxValue);
        }

        [Theory]
        [InlineData("mute")]
        [InlineData("mute mod")]
        public void ModMute_HasReplyOverloadMatchingTheUserOne(string command)
        {
            var overloads = typeof(Sanakan.Modules.Moderation).GetMethods()
                .Where(m => m.GetCustomAttributes(typeof(CommandAttribute), false).Cast<CommandAttribute>().Any(c => c.Text == command))
                .ToList();

            Assert.Equal(2, overloads.Count);
            var reply = Assert.Single(overloads, m => m.GetCustomAttributes(typeof(RequireReply), false).Any());
            var byUser = Assert.Single(overloads, m => m != reply);

            Assert.Equal(new[] { typeof(long), typeof(string) }, reply.GetParameters().Select(p => p.ParameterType));
            Assert.Equal(byUser.GetParameters().Skip(1).Select(p => p.ParameterType), reply.GetParameters().Select(p => p.ParameterType));
            Assert.Equal(
                byUser.GetCustomAttributes(false).Where(a => a is PreconditionAttribute or PriorityAttribute).Select(a => a.GetType()).OrderBy(t => t.Name),
                reply.GetCustomAttributes(false).Where(a => a is (PreconditionAttribute or PriorityAttribute) and not RequireReply).Select(a => a.GetType()).OrderBy(t => t.Name));
        }

        private static string MethodName(Sanakan.Services.Commands.SearchResult result)
            => result.Command.Match.Command.Summary;
    }
}
