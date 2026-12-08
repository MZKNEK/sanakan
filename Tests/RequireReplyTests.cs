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
    public class RequireReplyProbeModule : ModuleBase<ICommandContext>
    {
        [Command("rozwiaz"), RequireReply, Priority(1)]
        public Task ByReplyAsync(long duration = -1, [Remainder] string reason = "z raportu") => Task.CompletedTask;

        [Command("rozwiaz"), RequireReply(false), Priority(1)]
        public Task ByIdAsync(ulong id, long duration = -1, [Remainder] string reason = "z raportu") => Task.CompletedTask;
    }

    public class RequireReplyTests
    {
        private static ICommandContext Context(ulong? repliedTo)
        {
            var message = new Mock<IUserMessage>();
            message.SetupGet(x => x.Reference).Returns(repliedTo == null ? null : new MessageReference(repliedTo));
            var context = new Mock<ICommandContext>();
            context.SetupGet(x => x.Message).Returns(message.Object);
            context.SetupGet(x => x.User).Returns(Mock.Of<IUser>());
            return context.Object;
        }

        private static async Task<Sanakan.Services.Commands.SearchResult> ResolveAsync(string input, ulong? repliedTo)
        {
            var service = new CommandService();
            await service.AddModuleAsync<RequireReplyProbeModule>(null);
            return await service.GetExecutableCommandAsync(Context(repliedTo), input, null);
        }

        [Theory]
        [InlineData("rozwiaz", -1L, "z raportu")]
        [InlineData("rozwiaz 4", 4L, "z raportu")]
        [InlineData("rozwiaz 0 spam", 0L, "spam")]
        public async Task Reply_TakesDurationFirst(string input, long duration, string reason)
        {
            var result = await ResolveAsync(input, 77);

            Assert.Equal(2, result.Command.Match.Command.Parameters.Count);
            Assert.Equal(new object[] { duration, reason }, result.Command.Result.ArgValues.Select(x => x.BestMatch).ToArray());
        }

        [Fact]
        public async Task WithoutReply_TakesIdFirst()
        {
            var result = await ResolveAsync("rozwiaz 2342123444212 4 kara", null);

            Assert.Equal(3, result.Command.Match.Command.Parameters.Count);
            Assert.Equal(new object[] { 2342123444212UL, 4L, "kara" }, result.Command.Result.ArgValues.Select(x => x.BestMatch).ToArray());
        }

        [Fact]
        public async Task WithoutReplyOrId_FailsToParse()
        {
            var result = await ResolveAsync("rozwiaz", null);

            Assert.Null(result.Command);
            Assert.False(result.Result.IsSuccess);
        }

        [Fact]
        public void ModReport_SplitsOverloadsByReply()
        {
            var overloads = typeof(Sanakan.Modules.Moderation).GetMethods()
                .Where(m => m.GetCustomAttributes(typeof(CommandAttribute), false).Cast<CommandAttribute>().Any(c => c.Text == "raport"))
                .ToList();

            Assert.Equal(2, overloads.Count);
            Assert.Equal(new[] { false, true }, overloads
                .Select(m => m.GetCustomAttributes(typeof(RequireReply), false).Cast<RequireReply>().Single())
                .Select(r => r.CheckPermissionsAsync(Context(77), null, null).Result.IsSuccess)
                .OrderBy(x => x));
            Assert.Single(overloads.Select(m => m.GetCustomAttributes(typeof(PriorityAttribute), false).Cast<PriorityAttribute>().Single().Priority).Distinct());
        }
    }
}
