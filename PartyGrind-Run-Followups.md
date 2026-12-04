# PartyGrind: follow-up po Blood Furnace

## Hearthstone — do zdiagnozowania

Użytkownik zgłasza, że postacie nie używają Hearthstone. Nie jest jeszcze ustalone, w którym scenariuszu powinny go używać: powrót do miasta, koniec sesji, wyjście z instancji czy inna sytuacja. W PartyGrind nie znaleziono dotychczas ścieżki użycia Hearthstone. W Gatherbuddy ustawienie `HearthAndExit` istnieje, lecz ścieżka limitu czasu w `GatherbuddyBot` zatrzymuje bota bez widocznego wywołania Hearthstone; nie dowodzi to przyczyny zachowania PartyGrind.

Przed implementacją ustalić oczekiwany cel i moment użycia, bind location, dostępność przedmiotu i cooldown, warunki walki, obecną mapę oraz wpływ teleportacji na koordynację grupy. Zaplanować weryfikację skutecznego castu i zmiany mapy, timeout i bezpieczny fallback; nie zakładać, że Hearthstone zastępuje wyjście/reset instancji.

## Pozostałe tematy z runa

- Provisioning: rozdzielić przygotowanie i handel, potwierdzać wynik wymiany, diagnozować brak healthstone i ograniczyć zbędne oczekiwanie grupy.
- Immunity: rozróżnić odporność na kontrolę od odporności na obrażenia, rozważyć zakres i czas życia cache.
- Spam castów: sprawdzić wszystkie ścieżki stun i odrębnie odrzucenia bez stuna, zachowując wyjątki dla zdolności usuwających kontrolę.
- Transition/reset: sprawdzić odczyty reakcji w czasie teleportu, zmiany stanów resetu i pełne wejście w kolejny run.
- Diagnostyka: odróżnić oczekiwanie na zwykły cast od rzeczywistego wskrzeszania; zbadać powtórne Conjure Mana Gem i raporty stuck.
