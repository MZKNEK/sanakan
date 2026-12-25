#pragma warning disable 1591

using System;
using System.Net;

namespace Sanakan.Extensions
{
    public class CharacterInfoException : Exception
    {
        public CharacterInfoException(ulong character, HttpStatusCode code)
            : base($"Couldn't get card info! Character {character}: {(int)code} {code}")
        {
            Character = character;
            Code = code;
        }

        public ulong Character { get; }
        public HttpStatusCode Code { get; }
        public bool NotFound => Code == HttpStatusCode.NotFound;
    }
}
