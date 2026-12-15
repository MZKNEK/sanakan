using System;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Moq;
using Sanakan.Extensions;
using Sanakan.Services;
using Sanakan.Services.PocketWaifu;
using Xunit;

namespace Artifacts
{
    public class ProbeChannelAttribute : PreconditionAttribute
    {
        public const ulong CommandChannel = 1, WaifuChannel = 2, DevChannel = 3;

        private readonly ulong _channel;
        public ProbeChannelAttribute(ulong channel) => _channel = channel;

        public override Task<PreconditionResult> CheckPermissionsAsync(ICommandContext context, CommandInfo command, IServiceProvider services)
            => Task.FromResult(context.Channel.Id == _channel
                ? PreconditionResult.FromSuccess()
                : PreconditionResult.FromError($"To polecenie działa na kanale {_channel}"));
    }

    public class CommandRoutingProbeModule : ModuleBase<ICommandContext>
    {
        [Command("kolor"), ProbeChannel(ProbeChannelAttribute.CommandChannel)]
        public Task ColorAsync([Summary("kolor z listy (none - lista)")] FColor color = FColor.None, CurrencyType currency = CurrencyType.TC) => Task.CompletedTask;

        [Command("kolor strony"), ProbeChannel(ProbeChannelAttribute.WaifuChannel)]
        public Task SiteColorAsync([Summary("kolor w formacie hex")] string color) => Task.CompletedTask;

        [Command("ac"), ProbeChannel(ProbeChannelAttribute.DevChannel), Priority(1)]
        public Task GiveAcAsync(IUser user, long amount) => Task.CompletedTask;

        [Command("ac shop"), ProbeChannel(ProbeChannelAttribute.WaifuChannel)]
        public Task AcShopAsync(int itemNumber = 0) => Task.CompletedTask;
    }

    public class CommandRoutingTests
    {
        private static async Task<Sanakan.Services.Commands.SearchResult> ResolveAsync(string input, ulong channelId)
        {
            var service = new CommandService();
            await service.AddModuleAsync<CommandRoutingProbeModule>(null);

            var channel = new Mock<IMessageChannel>();
            channel.SetupGet(x => x.Id).Returns(channelId);
            var context = new Mock<ICommandContext>();
            context.SetupGet(x => x.Channel).Returns(channel.Object);
            context.SetupGet(x => x.User).Returns(Mock.Of<IUser>());

            return await service.GetExecutableCommandAsync(context.Object, input, null);
        }

        [Fact]
        public async Task LongerCommandOnWrongChannel_ReportsItsChannel()
        {
            var result = await ResolveAsync("kolor strony #ff9ce7", ProbeChannelAttribute.CommandChannel);

            Assert.Null(result.Command);
            Assert.Equal(CommandError.UnmetPrecondition, result.Result.Error);
            Assert.Equal($"To polecenie działa na kanale {ProbeChannelAttribute.WaifuChannel}", result.Result.ErrorReason);
        }

        [Fact]
        public async Task LongerCommandOnItsChannel_Runs()
        {
            var result = await ResolveAsync("kolor strony #ff9ce7", ProbeChannelAttribute.WaifuChannel);

            Assert.Equal("kolor strony", result.Command.Match.Alias);
            Assert.Equal(new object[] { "#ff9ce7" }, result.Command.Result.ArgValues.Select(x => x.BestMatch).ToArray());
        }

        [Fact]
        public async Task ShorterCommand_StillRunsOnItsChannel()
        {
            var result = await ResolveAsync("kolor pink sc", ProbeChannelAttribute.CommandChannel);

            Assert.Equal("kolor", result.Command.Match.Alias);
            Assert.Equal(new object[] { FColor.Pink, CurrencyType.SC }, result.Command.Result.ArgValues.Select(x => x.BestMatch).ToArray());
        }

        [Fact]
        public async Task ShorterCommandWithBadValue_KeepsItsParseError()
        {
            var result = await ResolveAsync("kolor rozowy", ProbeChannelAttribute.CommandChannel);

            Assert.Null(result.Command);
            Assert.Equal(CommandError.ParseFailed, result.Result.Error);
        }

        [Fact]
        public async Task BothFailingPreconditions_ReportTheLongerCommand()
        {
            var result = await ResolveAsync("ac shop 1", ProbeChannelAttribute.CommandChannel);

            Assert.Equal(CommandError.UnmetPrecondition, result.Result.Error);
            Assert.Equal($"To polecenie działa na kanale {ProbeChannelAttribute.WaifuChannel}", result.Result.ErrorReason);
        }

        [Fact]
        public async Task ShorterCommandOnWrongChannel_ReportsItsChannel()
        {
            var result = await ResolveAsync("kolor pink", ProbeChannelAttribute.WaifuChannel);

            Assert.Equal(CommandError.UnmetPrecondition, result.Result.Error);
            Assert.Equal($"To polecenie działa na kanale {ProbeChannelAttribute.CommandChannel}", result.Result.ErrorReason);
        }
    }
}
