#pragma warning disable 1591

using System;

namespace Sanakan.Database.Models
{
    public enum CharacterRequestStatus
    {
        Pending = 0,
        Accepted = 1,
        Rejected = 2,
        Cancelled = 3,
    }

    // a player's request for a card made with the magic wand (ItemType.NotAnItem); the wand is taken when the request
    // is made and given back when it is rejected or cancelled
    public class CharacterRequest
    {
        public ulong Id { get; set; }
        public ulong UserId { get; set; }
        // the character on Shinden or an existing made-up one; 0 asks for a new made-up character
        public ulong CharacterId { get; set; }
        public string Name { get; set; }
        public string Title { get; set; }
        // where the staff can read about a new made-up character
        public string Link { get; set; }
        // the quality of the wand taken, so the same one is given back
        public Quality WandQuality { get; set; }
        public CharacterRequestStatus Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        // Discord id of whoever accepted or rejected it, 0 when the site did not say
        public ulong ClosedBy { get; set; }
        public string Reason { get; set; }
        public ulong CardId { get; set; }
        public ulong CardCharacterId { get; set; }
    }
}
