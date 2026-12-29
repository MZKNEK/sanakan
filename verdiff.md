# 1.5.2.10

Data: 2026-12-29

- Dodano możliwość pobrania nicku gracza z Shindena po jego koncie na Discordzie poza Discordem.
- Przyspieszono wyszukiwanie postaci: tytuły serii przy wynikach pojawiają się od razu, bez czekania na sprawdzanie każdej postaci osobno.
- Przyspieszono wczytywanie list kart i historii wymian poza Discordem, bo nicki wszystkich graczy z listy są teraz pobierane jednocześnie.

## Techniczne

- Bot wysyła do Shindena znacznie mniej zapytań o nicki graczy i nigdy nie wysyła ich zbyt wielu naraz, więc przy długich listach nie blokuje innych zapytań.
