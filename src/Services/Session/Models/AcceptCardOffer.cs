#pragma warning disable 1591

using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Sanakan.Config;
using Sanakan.Extensions;
using Sanakan.Services.PocketWaifu;
using Sanakan.Services.Time;

namespace Sanakan.Services.Session.Models
{
    public class AcceptCardOffer : IAcceptActions
    {
        public IUserMessage Message { get; set; }
        public IUser User { get; set; }
        public SocketGuild Guild { get; set; }
        public DiscordSocketClient Client { get; set; }
        // the offer as it was shown in the question; the exchange happens only if it was not edited since
        public CardOffers.OfferView View { get; set; }
        public string Tag { get; set; }

        private readonly IConfig _config;
        private readonly ISystemTime _time;
        private readonly TagHelper _tags;

        public AcceptCardOffer(IConfig config, ISystemTime time, TagHelper tags)
        {
            _config = config;
            _time = time;
            _tags = tags;
        }

        private string NameOf(ulong id)
        {
            if (id == User.Id)
                return User.GetUserNickInGuild();

            var user = (IUser)Guild?.GetUser(id) ?? Client?.GetUser(id);
            return user?.GetUserNickInGuild();
        }

        public async Task<bool> OnAccept(SessionContext context)
        {
            var offer = View.Offer;
            CardOffers.Result result;
            using (var db = new Database.DatabaseContext(_config))
            {
                result = await CardOffers.AcceptAsync(db, _time, _tags, offer.Id, User.Id, offer.Revision, Tag, NameOf);
            }

            var prefix = _config.Get().Prefix;
            if (!result.Ok)
            {
                await Message.ModifyAsync(x => x.Embed = $"{User.Mention} nie udało się przyjąć oferty #{offer.Id}: {CardOffers.Describe(result, View.Other(User.Id))}"
                    .ToEmbedMessage(EMType.Error).Build());
                return true;
            }

            var done = new CardOffers.OfferView { Offer = offer, State = CardOffers.OfferState.Accepted, Cards = View.Cards };
            await Message.ModifyAsync(x => x.Embed = CardOffers.BuildEmbed(done, $"✅ Oferta #{offer.Id} przyjęta, wymiana zakończona", prefix));

            var other = await CardOffers.ResolveUserAsync(Client, View.Other(User.Id));
            await CardOffers.NotifyAsync(other, CardOffers.WithAlterLink(CardOffers.BuildEmbed(done, $"✅ {NameOf(User.Id)} przyjmuje Twoją ofertę #{offer.Id}", prefix), offer.Id));
            return true;
        }

        public async Task<bool> OnDecline(SessionContext context)
        {
            await Message.ModifyAsync(x => x.Embed = $"{User.Mention} oferta #{View.Offer.Id} nadal czeka na Twoją odpowiedź.".ToEmbedMessage(EMType.Info).Build());
            return true;
        }
    }
}
