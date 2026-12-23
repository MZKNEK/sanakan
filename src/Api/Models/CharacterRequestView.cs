#pragma warning disable 1591

using System;
using Sanakan.Database.Models;

namespace Sanakan.Api.Models
{
    /// <summary>
    /// Zgłoszenie postaci z magicznej rózgi
    /// </summary>
    public class CharacterRequestView
    {
        /// <summary>
        /// Numer zgłoszenia
        /// </summary>
        public ulong Id { get; set; }
        /// <summary>
        /// Id Discord gracza (tekst)
        /// </summary>
        public string UserId { get; set; }
        /// <summary>
        /// Id postaci z shindena albo istniejącej wymyślonej postaci; 0 - nowa wymyślona postać
        /// </summary>
        public ulong CharacterId { get; set; }
        /// <summary>
        /// Imię i nazwisko postaci
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Tytuł
        /// </summary>
        public string Title { get; set; }
        /// <summary>
        /// Link z informacjami o nowej wymyślonej postaci
        /// </summary>
        public string Link { get; set; }
        /// <summary>
        /// pending, accepted, rejected, cancelled
        /// </summary>
        public CharacterRequestStatus Status { get; set; }
        /// <summary>
        /// Kiedy zgłoszono
        /// </summary>
        public DateTime CreatedAt { get; set; }
        /// <summary>
        /// Kiedy przyjęto, odrzucono albo wycofano
        /// </summary>
        public DateTime? ClosedAt { get; set; }
        /// <summary>
        /// Id Discord osoby, która zamknęła zgłoszenie (tekst); "0", gdy strona jej nie podała
        /// </summary>
        public string ClosedBy { get; set; }
        /// <summary>
        /// Powód odrzucenia
        /// </summary>
        public string Reason { get; set; }
        /// <summary>
        /// Wid karty, którą dostał gracz; 0 przed przyjęciem
        /// </summary>
        public ulong CardId { get; set; }
        /// <summary>
        /// Id postaci tej karty (nowa wymyślona postać dostaje je przy przyjęciu)
        /// </summary>
        public ulong CardCharacterId { get; set; }

        public static CharacterRequestView Of(CharacterRequest request) => new CharacterRequestView
        {
            Id = request.Id,
            UserId = request.UserId.ToString(),
            CharacterId = request.CharacterId,
            Name = request.Name,
            Title = request.Title,
            Link = request.Link,
            Status = request.Status,
            CreatedAt = request.CreatedAt,
            ClosedAt = request.ClosedAt,
            ClosedBy = request.ClosedBy.ToString(),
            Reason = request.Reason,
            CardId = request.CardId,
            CardCharacterId = request.CardCharacterId,
        };
    }

    /// <summary>
    /// Nowe zgłoszenie: characterId postaci z shindena (karta powstaje od razu) albo istniejącej wymyślonej postaci,
    /// albo bez characterId nowa wymyślona postać z name, title i link
    /// </summary>
    public class CharacterRequestCreate
    {
        /// <summary>
        /// Id postaci; puste lub 0 dla nowej wymyślonej postaci
        /// </summary>
        public ulong? CharacterId { get; set; }
        /// <summary>
        /// Imię i nazwisko nowej postaci (do 100 znaków)
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Tytuł nowej postaci (do 200 znaków)
        /// </summary>
        public string Title { get; set; }
        /// <summary>
        /// Link http(s) z informacjami o nowej postaci (do 500 znaków)
        /// </summary>
        public string Link { get; set; }
    }

    /// <summary>
    /// Przyjęcie zgłoszenia
    /// </summary>
    public class CharacterRequestAccept
    {
        /// <summary>
        /// Id istniejącej wymyślonej postaci, do której trafi karta zamiast nowej postaci (tylko przy zgłoszeniu nowej postaci)
        /// </summary>
        public ulong? CharacterId { get; set; }
        /// <summary>
        /// Id Discord osoby, która przyjmuje (liczba albo tekst)
        /// </summary>
        public ulong? By { get; set; }
    }

    /// <summary>
    /// Odrzucenie zgłoszenia
    /// </summary>
    public class CharacterRequestReject
    {
        /// <summary>
        /// Powód, który dostanie gracz (do 300 znaków)
        /// </summary>
        public string Reason { get; set; }
        /// <summary>
        /// Id Discord osoby, która odrzuca (liczba albo tekst)
        /// </summary>
        public ulong? By { get; set; }
    }
}
