#pragma warning disable 1591

using System;
using System.Collections.Generic;

namespace Sanakan.Database.Models
{
    // expired and invalid (a card destroyed or moved to someone else) are not stored, they are read from the dates and cards
    public enum CardOfferStatus
    {
        Open = 0,
        Accepted = 1,
        Declined = 2,
        Cancelled = 3,
    }

    // an exchange proposal kept until the side whose turn it is accepts it; every edit passes the turn to the other side
    public class CardOffer
    {
        public ulong Id { get; set; }
        // the player who made the offer
        public ulong User1Id { get; set; }
        public ulong User2Id { get; set; }
        public ulong AwaitingUserId { get; set; }
        public CardOfferStatus Status { get; set; }
        // raised on every edit, so a confirmation shown before an edit cannot accept the new content
        public int Revision { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        // the tags each player puts on the cards they receive
        public string User1Tag { get; set; }
        public string User2Tag { get; set; }

        public virtual ICollection<CardOfferCard> Cards { get; set; } = new List<CardOfferCard>();
    }

    public class CardOfferCard
    {
        public ulong OfferId { get; set; }
        public ulong CardId { get; set; }
        // the owner when the card was put into the offer; the offer is invalid once the card is no longer theirs
        public ulong FromUserId { get; set; }

        public virtual CardOffer Offer { get; set; }
    }

    // an earlier content of an offer, saved when it is edited; the current one stays in CardOffer
    public class CardOfferRevision
    {
        public ulong Id { get; set; }
        public ulong OfferId { get; set; }
        public int Revision { get; set; }
        public ulong AuthorId { get; set; }
        public DateTime CreatedAt { get; set; }
        // card ids separated by commas
        public string User1Cards { get; set; }
        public string User2Cards { get; set; }

        public virtual CardOffer Offer { get; set; }
    }
}
