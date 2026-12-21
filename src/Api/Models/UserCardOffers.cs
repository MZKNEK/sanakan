#pragma warning disable 1591

using System;
using System.Collections.Generic;
using System.Linq;
using Sanakan.Database.Models;
using Sanakan.Services.PocketWaifu;

namespace Sanakan.Api.Models
{
    /// <summary>
    /// Nowa oferta wymiany
    /// </summary>
    public class CardOfferRequest
    {
        /// <summary>
        /// Id gracza na discordzie, któremu składana jest oferta (jako tekst, bo przekracza zakres liczb w JS)
        /// </summary>
        public string Partner { get; set; }
        /// <summary>
        /// WID własnych kart, które oddajesz
        /// </summary>
        public List<ulong> Give { get; set; }
        /// <summary>
        /// WID kart gracza, które chcesz dostać
        /// </summary>
        public List<ulong> Take { get; set; }
        /// <summary>
        /// Oznaczenie (tag) dla otrzymanych kart, bez spacji (opcjonalne)
        /// </summary>
        public string Tag { get; set; }
    }

    /// <summary>
    /// Zmiana oferty; po zmianie oferta czeka na akceptację drugiej strony
    /// </summary>
    public class CardOfferChange
    {
        /// <summary>
        /// WID własnych kart, które oddajesz
        /// </summary>
        public List<ulong> Give { get; set; }
        /// <summary>
        /// WID kart drugiego gracza, które chcesz dostać
        /// </summary>
        public List<ulong> Take { get; set; }
        /// <summary>
        /// Oznaczenie (tag) dla otrzymanych kart, bez spacji; null lub pusty zostawia poprzednie
        /// </summary>
        public string Tag { get; set; }
    }

    /// <summary>
    /// Przyjęcie oferty
    /// </summary>
    public class CardOfferAccept
    {
        /// <summary>
        /// Numer wersji oferty, którą widział gracz (pole revision); gdy oferta zmieniła się od tamtej pory, przyjęcie jest odrzucane
        /// </summary>
        public int? Revision { get; set; }
        /// <summary>
        /// Oznaczenie (tag) dla otrzymanych kart, bez spacji; null lub pusty zostawia to zapisane w ofercie
        /// </summary>
        public string Tag { get; set; }
    }

    /// <summary>
    /// Zmiana tylko Twojego oznaczenia w ofercie
    /// </summary>
    public class CardOfferTagChange
    {
        /// <summary>
        /// Oznaczenie (tag) dla otrzymanych kart, bez spacji; null lub pusty je usuwa
        /// </summary>
        public string Tag { get; set; }
    }

    /// <summary>
    /// Oferta wymiany widziana z Twojej strony
    /// </summary>
    public class UserCardOffer
    {
        /// <summary>
        /// Numer oferty (ten sam co w poleceniach bota)
        /// </summary>
        public ulong Id { get; set; }
        /// <summary>
        /// Stan: open, invalid (karta zniknęła lub zmieniła właściciela), expired, accepted, declined, cancelled
        /// </summary>
        public CardOffers.OfferState State { get; set; }
        /// <summary>
        /// Czy to Ty złożyłeś ofertę
        /// </summary>
        public bool Proposed { get; set; }
        /// <summary>
        /// Id drugiego gracza na discordzie
        /// </summary>
        public string PartnerId { get; set; }
        /// <summary>
        /// Czy oferta czeka na Twoją odpowiedź
        /// </summary>
        public bool YourTurn { get; set; }
        /// <summary>
        /// Numer wersji, rośnie przy każdej zmianie
        /// </summary>
        public int Revision { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        /// <summary>
        /// Kiedy otwarta oferta wygaśnie (14 dni od ostatniej zmiany)
        /// </summary>
        public DateTime ExpiresAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        /// <summary>
        /// Twoje oznaczenie dla otrzymanych kart
        /// </summary>
        public string Tag { get; set; }
        /// <summary>
        /// Karty, które oddajesz
        /// </summary>
        public List<CardOfferCardInfo> Give { get; set; }
        /// <summary>
        /// Karty, które dostajesz
        /// </summary>
        public List<CardOfferCardInfo> Take { get; set; }

        public static UserCardOffer From(CardOffers.OfferView view, ulong userId)
        {
            var offer = view.Offer;
            var partner = view.Other(userId);
            return new UserCardOffer
            {
                Id = offer.Id,
                State = view.State,
                Proposed = offer.User1Id == userId,
                PartnerId = partner.ToString(),
                YourTurn = view.State == CardOffers.OfferState.Open && offer.AwaitingUserId == userId,
                Revision = offer.Revision,
                CreatedAt = offer.CreatedAt,
                UpdatedAt = offer.UpdatedAt,
                ExpiresAt = view.ExpiresAt,
                ClosedAt = offer.ClosedAt,
                Tag = offer.User1Id == userId ? offer.User1Tag : offer.User2Tag,
                Give = view.From(userId).Select(CardOfferCardInfo.From).ToList(),
                Take = view.From(partner).Select(CardOfferCardInfo.From).ToList(),
            };
        }
    }

    /// <summary>
    /// Wersja oferty z historii zmian, widziana z Twojej strony
    /// </summary>
    public class CardOfferVersion
    {
        /// <summary>
        /// Numer wersji (0 - złożenie oferty)
        /// </summary>
        public int Revision { get; set; }
        /// <summary>
        /// Id gracza na discordzie, który złożył lub zmienił ofertę do tej postaci
        /// </summary>
        public string AuthorId { get; set; }
        /// <summary>
        /// Czy to Twoja wersja
        /// </summary>
        public bool ByYou { get; set; }
        public DateTime CreatedAt { get; set; }
        /// <summary>
        /// Karty, które oddajesz w tej wersji
        /// </summary>
        public List<CardOfferCardInfo> Give { get; set; }
        /// <summary>
        /// Karty, które dostajesz w tej wersji
        /// </summary>
        public List<CardOfferCardInfo> Take { get; set; }

        public static CardOfferVersion From(CardOffers.OfferVersion version, ulong userId, ulong partnerId) => new CardOfferVersion
        {
            Revision = version.Revision,
            AuthorId = version.AuthorId.ToString(),
            ByYou = version.AuthorId == userId,
            CreatedAt = version.CreatedAt,
            Give = version.From(userId).Select(CardOfferCardInfo.From).ToList(),
            Take = version.From(partnerId).Select(CardOfferCardInfo.From).ToList(),
        };
    }

    /// <summary>
    /// Karta w ofercie, według jej obecnego stanu
    /// </summary>
    public class CardOfferCardInfo
    {
        /// <summary>
        /// WID karty
        /// </summary>
        public ulong Id { get; set; }
        /// <summary>
        /// Nazwa postaci (null, gdy karta nie istnieje)
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Id postaci na shindenie (null, gdy karta nie istnieje)
        /// </summary>
        public ulong? Character { get; set; }
        /// <summary>
        /// Obecna jakość karty (null, gdy karta nie istnieje)
        /// </summary>
        public Rarity? Rarity { get; set; }
        /// <summary>
        /// Oznaczenia (tagi) nadane karcie przez obecnego właściciela (null, gdy karta nie istnieje)
        /// </summary>
        public List<string> Tags { get; set; }
        /// <summary>
        /// none; blocked - nie można jej teraz wymienić (niewymienialna, talia, klatka, wyprawa...), co blokuje przyjęcie;
        /// gone - karta nie istnieje; moved - ma ją już ktoś inny (gone i moved unieważniają ofertę)
        /// </summary>
        public CardOffers.CardProblem Problem { get; set; }

        public static CardOfferCardInfo From(CardOffers.OfferCard card) => new CardOfferCardInfo
        {
            Id = card.CardId,
            Name = card.Card?.Name,
            Character = card.Card?.Character,
            Rarity = card.Card?.Rarity,
            Tags = card.Card?.Tags?.Select(x => x.Name).ToList(),
            Problem = card.Problem,
        };
    }

    /// <summary>
    /// Karty do wymiany z drugim graczem według list życzeń
    /// </summary>
    public class CardMatches
    {
        /// <summary>
        /// Id drugiego gracza na discordzie
        /// </summary>
        public string PartnerId { get; set; }
        /// <summary>
        /// Karty drugiego gracza pasujące do Twojej listy życzeń
        /// </summary>
        public List<CardMatch> ForMe { get; set; }
        /// <summary>
        /// Czy lista życzeń drugiego gracza jest prywatna (wtedy ForPartner jest puste)
        /// </summary>
        public bool PartnerWishlistPrivate { get; set; }
        /// <summary>
        /// Twoje karty pasujące do listy życzeń drugiego gracza
        /// </summary>
        public List<CardMatch> ForPartner { get; set; }
    }

    /// <summary>
    /// Karta pasująca do listy życzeń
    /// </summary>
    public class CardMatch
    {
        /// <summary>
        /// WID karty
        /// </summary>
        public ulong Id { get; set; }
        /// <summary>
        /// Nazwa postaci
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Id postaci na shindenie
        /// </summary>
        public ulong Character { get; set; }
        public Rarity Rarity { get; set; }
        public Dere Dere { get; set; }
        /// <summary>
        /// Czy karta jest wymienialna (false - trzeba ją najpierw wyzwolić)
        /// </summary>
        public bool IsTradable { get; set; }
        /// <summary>
        /// Oznaczenia (tagi) nadane karcie przez jej właściciela
        /// </summary>
        public List<string> Tags { get; set; }
        /// <summary>
        /// Czy kartę można teraz oddać temu graczowi (jest wymienialna, nie jest w talii, klatce, na wyprawie itd.)
        /// </summary>
        public bool CanGiveNow { get; set; }
    }
}
