using System.Linq;
using Sanakan.Modules;
using Xunit;

namespace Artifacts
{
    public class LotteryMuteTests
    {
        [Fact]
        public void MuteDuration_CoversTheWholeRange_FromTwelveToThirtySixHours()
        {
            var rolls = Enumerable.Range(0, 5000).Select(_ => Moderation.RollLotteryMuteHours()).ToList();

            Assert.All(rolls, x => Assert.InRange(x, 12, 36));
            Assert.Contains(12L, rolls);
            Assert.Contains(36L, rolls);
            Assert.Equal(25d, Moderation.LotteryMuteChance);
        }
    }
}
