#pragma warning disable 1591

using System.Threading.Tasks;
using Discord;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Services.Session.Models
{
    public class AcceptGalleryLimitIncrease : IAcceptActions
    {
        public IUserMessage Message { get; set; }
        public IUser User { get; set; }
        public int FromSlots { get; set; }
        public uint Count { get; set; }

        private readonly Waifu _waifu;
        private readonly IConfig _config;

        public AcceptGalleryLimitIncrease(Waifu waifu, IConfig config)
        {
            _waifu = waifu;
            _config = config;
        }

        public async Task<bool> OnAccept(SessionContext context)
        {
            var result = await _waifu.IncreaseGalleryLimitAsync(_config, User, FromSlots, Count);
            await Message.ModifyAsync(x => x.Embed = result);
            return true;
        }

        public async Task<bool> OnDecline(SessionContext context)
        {
            await Message.ModifyAsync(x => x.Embed = $"{User.Mention} anulowano zwiększenie limitu galerii.".ToEmbedMessage(EMType.Info).Build());
            return true;
        }
    }
}
