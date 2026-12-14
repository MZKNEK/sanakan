#pragma warning disable 1591

using System.Threading.Tasks;
using Discord;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Services.Session.Models
{
    public class AcceptCardLimitIncrease : IAcceptActions
    {
        public IUserMessage Message { get; set; }
        public IUser User { get; set; }
        public long FromLimit { get; set; }
        public uint Count { get; set; }

        private readonly Waifu _waifu;
        private readonly IConfig _config;

        public AcceptCardLimitIncrease(Waifu waifu, IConfig config)
        {
            _waifu = waifu;
            _config = config;
        }

        public async Task<bool> OnAccept(SessionContext context)
        {
            var result = await _waifu.IncreaseCardLimitAsync(_config, User, FromLimit, Count);
            await Message.ModifyAsync(x => x.Embed = result);
            return true;
        }

        public async Task<bool> OnDecline(SessionContext context)
        {
            await Message.ModifyAsync(x => x.Embed = $"{User.Mention} anulowano zwiększenie limitu kart.".ToEmbedMessage(EMType.Info).Build());
            return true;
        }
    }
}
