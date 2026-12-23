# 1.5.2.2

Data: 2026-12-23

- Zwiększono limit długości animacji ustawianej kamerą: przy zalecanym rozmiarze karty mieści się teraz około 439 klatek zamiast 219, a na kartach ultimate około 404 zamiast 202.
- Zwiększono limit wielkości animowanych obrazków w profilu.
- Zmieniono komunikat po odrzuceniu obrazka karty: podaje teraz dopuszczalną wagę pliku, wymiary i formaty, a przy kamerze także, ile klatek się zmieści.
- Naprawiono komunikat przy zbyt ciężkim pliku, który zamiast o wadze mówił o niedozwolonym rozszerzeniu.
- Dodano osobny komunikat, gdy obrazka nie da się zapisać, bo bot ma chwilowo za mało pamięci.
- Przyspieszono rysowanie ruchomych profili i zmniejszono ryzyko, że przy dużym obciążeniu bota wyjdą nieruchome.

## Techniczne

- Rysowanie animowanych kart i profili zużywa teraz mniej więcej o połowę mniej pamięci.
- Bot zapisuje w dzienniku przypadki, gdy przy rysowaniu obrazków zabraknie pamięci, oraz bardzo duże animacje.
