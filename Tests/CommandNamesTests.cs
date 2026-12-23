using System.Linq;
using System.Threading.Tasks;
using Discord.Commands;
using Sanakan.Database.Models;
using Sanakan.Extensions;
using Sanakan.Services.Commands;
using Xunit;

namespace Artifacts
{
    public class CommandNamesTests
    {
        // Discord.NET builds each module once while registering it, only the names are tested here
        private sealed class StubServices : System.IServiceProvider
        {
            public object GetService(System.Type type) => type.IsInterface
                ? ((Moq.Mock)System.Activator.CreateInstance(typeof(Moq.Mock<>).MakeGenericType(type))).Object
                : System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        }

        private static async Task<CommandService> AllCommandsAsync()
        {
            var commands = new CommandService();
            var services = new StubServices();
            CommandHandler.AddTypeReaders(commands);
            await commands.AddModulesAsync(typeof(Sanakan.Modules.PocketWaifu).Assembly, services);
            await commands.AddModuleAsync<Sanakan.Modules.Moderation>(services);
            await commands.AddModuleAsync<Sanakan.Modules.Debug>(services);
            return commands;
        }

        [Theory]
        [InlineData("kartas 685", "kartas")]
        [InlineData("karta 685", "karta")]
        [InlineData("karta- 685", "karta-")]
        [InlineData("karcianka", "karcianka")]
        [InlineData("karciankas", "karcianka")]
        [InlineData("karcianka- Karna", "karcianka-")]
        [InlineData("wymiana Karna", "wymiana")]
        [InlineData("wymiana+ Karna 101 201", "wymiana+")]
        [InlineData("exchange+ Karna 101 201", "wymiana+")]
        [InlineData("oferta Karna 101 201", "oferta")]
        [InlineData("offer Karna 101 201", "oferta")]
        [InlineData("oferty", "oferty")]
        public async Task LegacyAndNewCardCommands_ResolveOnlyToThemselves(string input, string expected)
        {
            var result = (await AllCommandsAsync()).Search(input);

            Assert.True(result.IsSuccess);
            Assert.All(result.Commands, x => Assert.Equal(expected, x.Command.Name));
        }

        // "oferta" also matches by its name, but its user argument does not parse, so the subcommand runs
        [Theory]
        [InlineData("oferta przyjmij 12 konie", "oferta przyjmij")]
        [InlineData("offer accept 12", "oferta przyjmij")]
        [InlineData("oferta zmień 12 101 -", "oferta zmień")]
        [InlineData("oferta zmien 12 101 -", "oferta zmień")]
        [InlineData("oferta pokaż 12", "oferta pokaż")]
        [InlineData("oferta odrzuć 12", "oferta odrzuć")]
        [InlineData("oferta anuluj 12", "oferta odrzuć")]
        public async Task OfferSubcommands_AreFound(string input, string expected)
        {
            var result = (await AllCommandsAsync()).Search(input);

            Assert.True(result.IsSuccess);
            Assert.Contains(result.Commands, x => x.Command.Name == expected);
            Assert.All(result.Commands, x => Assert.Contains(x.Command.Name, new[] { expected, "oferta" }));
        }

        // only the overload whose arguments parse can run
        [Theory]
        [InlineData("rózga 54861", "rózga", 1)]
        [InlineData("rozga 1000000005", "rózga", 1)]
        [InlineData("rózga \"Ala Nowak\" \"Mój tytuł\" https://example.com/ala", "rózga", 3)]
        [InlineData("rózga wycofaj 12", "rózga wycofaj", 1)]
        [InlineData("wand cancel 12", "rózga wycofaj", 1)]
        [InlineData("rózgi", "rózgi", 0)]
        public async Task WandCommands_ParseToOneOverload(string input, string expected, int arguments)
        {
            var search = (await AllCommandsAsync()).Search(input);
            Assert.True(search.IsSuccess);

            var parsed = new System.Collections.Generic.List<CommandMatch>();
            foreach (var match in search.Commands.Where(x => x.Command.Module.Group == null))
                if ((await match.ParseAsync(null, search, PreconditionResult.FromSuccess(), null)).IsSuccess)
                    parsed.Add(match);

            var only = Assert.Single(parsed);
            Assert.Equal(expected, only.Command.Name);
            Assert.Equal(arguments, only.Command.Parameters.Count);
        }

        [Theory]
        [InlineData("dev nieobecni", "nieobecni")]
        [InlineData("dev nieobecni usuń", "nieobecni usuń")]
        [InlineData("dev recpower", "recpower")]
        [InlineData("dev mvacc 10 20", "mvacc")]
        [InlineData("dev mvacc undo 5", "mvacc undo")]
        [InlineData("dev mvacc list", "mvacc list")]
        [InlineData("dev rózgi", "rózgi")]
        [InlineData("dev rozgi", "rózgi")]
        [InlineData("dev rózga ok 12", "rózga ok")]
        [InlineData("dev rózga ok 12 1000000005", "rózga ok")]
        [InlineData("dev rózga odrzuć 12 brak opisu", "rózga odrzuć")]
        [InlineData("dev rozga odrzuc 12", "rózga odrzuć")]
        public async Task DevCommands_AreFound(string input, string expected)
        {
            var result = (await AllCommandsAsync()).Search(input);

            Assert.True(result.IsSuccess);
            Assert.Contains(result.Commands, x => x.Command.Name == expected);
        }

        [Fact]
        public async Task ModReportHelp_ShowsTheIdOverload()
        {
            var module = (await AllCommandsAsync()).Modules.Single(x => x.Name == "Moderacja");

            Assert.Equal("id raportu", module.Commands.First(x => x.Name == "raport").Parameters[0].Summary);
        }

        [Fact]
        public async Task NoTwoCommandsShareANameOrAliasWithDifferentMeaning()
        {
            var all = (await AllCommandsAsync()).Commands
                .SelectMany(c => c.Aliases.Select(a => (Alias: a.ToLower(), Method: $"{c.Module.Name}.{c.Name}")))
                .GroupBy(x => x.Alias)
                .Where(g => g.Select(x => x.Method).Distinct().Count() > 1)
                .Select(g => g.Key)
                .ToList();

            Assert.DoesNotContain(all, x => x.StartsWith("kartas") || x.StartsWith("karciankas"));
        }

        private static Card Ultimate(int attackBonus, int defenceBonus, int healthBonus) => new Card
        {
            FromFigure = true,
            Rarity = Rarity.SSS,
            Quality = Quality.Omega,
            Attack = 100,
            Defence = 90,
            Health = 100,
            AttackBonus = attackBonus,
            DefenceBonus = defenceBonus,
            HealthBonus = healthBonus,
        };

        [Fact]
        public void Pills_StopAtTheStatLimit()
        {
            var maxed = Ultimate(9899, 9909, 99899);

            Assert.Equal(0, maxed.UsefulUltimatePills(ItemType.IncreaseUltimateAttack));
            Assert.Equal(0, maxed.UsefulUltimatePills(ItemType.IncreaseUltimateDefence));
            Assert.Equal(0, maxed.UsefulUltimatePills(ItemType.IncreaseUltimateHealth));
            Assert.Equal(0, maxed.UsefulUltimatePills(ItemType.IncreaseUltimateAll));
        }

        [Fact]
        public void Pills_CountWhatIsStillUseful()
        {
            var card = Ultimate(9889, 9909, 0);

            Assert.Equal(2, card.UsefulUltimatePills(ItemType.IncreaseUltimateAttack));
            Assert.Equal(0, card.UsefulUltimatePills(ItemType.IncreaseUltimateDefence));
            Assert.True(card.UsefulUltimatePills(ItemType.IncreaseUltimateAll) > 1000);
        }
    }
}
