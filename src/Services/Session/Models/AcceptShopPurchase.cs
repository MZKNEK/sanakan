#pragma warning disable 1591

using System.Threading.Tasks;
using Discord;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Services.Session.Models
{
    public class AcceptShopPurchase : IAcceptActions
    {
        public IUserMessage Message { get; set; }
        public IUser User { get; set; }
        public Waifu.ShopPurchase Purchase { get; set; }

        private readonly Waifu _waifu;
        private readonly IConfig _config;

        public AcceptShopPurchase(Waifu waifu, IConfig config)
        {
            _waifu = waifu;
            _config = config;
        }

        public async Task<bool> OnAccept(SessionContext context)
        {
            var result = await _waifu.CompleteShopPurchaseAsync(_config, User, Purchase);
            await Message.ModifyAsync(x => x.Embed = result);
            return true;
        }

        public async Task<bool> OnDecline(SessionContext context)
        {
            await Message.ModifyAsync(x => x.Embed = $"{User.Mention} anulowano zakup.".ToEmbedMessage(EMType.Info).Build());
            return true;
        }
    }
}
