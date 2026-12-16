using System.Linq;
using System.Threading.Tasks;
using Discord.Commands;
using Sanakan.Services;
using Sanakan.Services.Commands;
using Xunit;

namespace Artifacts
{
    public class HelpListTests
    {
        private sealed class StubServices : System.IServiceProvider
        {
            public object GetService(System.Type type) => type.IsInterface
                ? ((Moq.Mock)System.Activator.CreateInstance(typeof(Moq.Mock<>).MakeGenericType(type))).Object
                : System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        }

        private static async Task<(Helper Helper, CommandService Commands)> CreateAsync()
        {
            var commands = new CommandService();
            CommandHandler.AddTypeReaders(commands);
            var helper = new Helper(new FakeConfig(), new ListLogger());
            helper.PublicModulesInfo = await commands.AddModulesAsync(typeof(Sanakan.Modules.PocketWaifu).Assembly, new StubServices());
            return (helper, commands);
        }

        // the full list grew past one Discord message (2000 characters), then the reply failed and nothing was shown
        [Fact]
        public async Task PublicHelp_FitsInMessages_AndListsEveryModule()
        {
            var (helper, _) = await CreateAsync();

            var messages = helper.GivePublicHelp("..");

            Assert.All(messages, x => Assert.InRange(x.Length, 1, Helper.MessageLimit));
            var all = string.Join("\n", messages);
            Assert.StartsWith("**Lista poleceń:**", messages[0]);
            Assert.Contains("`wymiana+`", all);
            Assert.Contains("`wymiana`", all);
            Assert.EndsWith("aby uzyskać informacje dotyczące danego polecenia." + System.Environment.NewLine, messages[^1]);
            foreach (var module in new[] { "Zabawy", "Ogólne", "PocketWaifu", "Profil", "Shinden" })
                Assert.Single(messages, x => x.Contains($"**{module}:**"));
            Assert.All(messages.Skip(1), x => Assert.False(x.StartsWith("\n")));
        }
    }
}
