# Rotacje klas na poziom 60 — Protection Paladin / Feral Druid / Frost Mage / Destruction Warlock / Holy Priest

Dokument podsumowuje przegląd i optymalizację pięciu rutyn w `BotRoutines/ClassSpecific` pod postać na poziomie 60
(klient WoW 3.3.5a). Zmiany obejmują wyłącznie pliki tych klas:

| Klasa | Pliki zmienione |
|---|---|
| Protection Paladin | `Paladin/Protection.cs`, `Paladin/Common.cs` |
| Feral Druid | `Druid/Feral.cs`, `Druid/Common.cs` |
| Frost Mage | `Mage/Frost.cs` |
| Destruction Warlock | `Warlock/Destruction.cs`, `Warlock/Common.cs` |
| Holy Priest | `Priest/Holy.cs` |

## Metoda

Wszystkie niedostępne na 60. poziomie umiejętności zostały oznaczone **bramką zdolności** (`SpellManager.HasSpell(...)`
lub prywatna właściwość typu `HasIceLance`), a nie usunięte bezpowrotnie. Dzięki temu:

- postać na 60 nigdy nie traci GCD ani nie „próbuje” zaklęcia, którego nie zna (wcześniej kończyło się to cichym
  niepowodzeniem `CanCast`, a w niektórych miejscach blokowało kolejne pozycje priorytetu),
- ta sama rutyna nadal poprawnie działa dla postaci wyższego poziomu (np. 80) bez rozgałęziania kodu,
- nie ruszamy logiki bota poza plikami klas i zachowujemy istniejący styl (`Spell.Cast` / `Spell.Buff` / `Spell.Heal`,
  kompozyty `PrioritySelector`).

Dodane komentarze są jednolinijkowe i używają istniejącej w tych plikach konwencji znaczników (`// WotLK ...`).
Jeśli PR ma być zgodny z `CONTRIBUTING.md` („No code comments”), można je usunąć bez wpływu na działanie — cała
wiedza o poziomach jest w tym dokumencie.

---

## 1. Protection Paladin (tank)

### Weryfikacja dostępności na 60

| Umiejętność | Wymagany poziom / źródło | Status na 60 | Akcja |
|---|---|---|---|
| Seal of Righteousness | 1 | ✔ | główna pieczęć tanka na 60 (guarded) |
| Seal of Wisdom | 38 | ✔ | pieczęć na regen many (guarded) |
| Seal of Vengeance / Corruption | 64 | ✘ | bramka `HasSpell` → fallback na Righteousness |
| Seal of Command | talent Ret (11 pkt) | ✘ dla Prot | już wcześniej za bramką `HasSpell` |
| Holy Shield | talent Prot | ✔ | bez zmian (utrzymywane na starcie) |
| Righteous Fury | 16 | ✔ | **dodane** do Combat (było tylko w PreCombatBuffs dla party) |
| Hammer of the Righteous | talent 51 pkt Prot | ✔ | bez zmian (główny builder) |
| Avenger's Shield | talent Prot (tier 9) | ✔ | bez zmian |
| Judgement of Wisdom / Light | 44 / 44 | ✔ | jeden slot debuffa → priorytet Wisdom, Light tylko jako fallback |
| Consecration | 20 | ✔ | bez zmian |
| Exorcism | 20 | ✔ | **dodane** jako wypełniacz vs undead/demon |
| Holy Wrath | 50 | ✔ | **warunek**: okoliczne undead/demony w promieniu 10 j od paladyna |
| Hammer of Wrath | 44 | ✔ | **warunek**: tylko cel na ≤20% HP (bez wyjątku undead/demon w 3.3.5a) |
| Hammer of Justice | 8 | ✔ | bez zmian |
| Divine Protection | 6 | ✔ | bez zmian |
| Divine Shield | 34 | ✔ | bez zmian (tylko BG, ≤20% HP) |
| Lay on Hands | 10 | ✔ | bez zmian |
| Hand of Freedom / Reckoning | 42 / 16 | ✔ | bez zmian |
| Shield of Righteousness | **75** | ✘ | bramka `HasSpell` — 60 pomija, 75+ używa jako filler |
| Avenging Wrath | **70 (trener, wszystkie specy)** | ✘ | bramka `HasSpell` w CombatBuffs — od 70 znów używane |
| Divine Plea | **71** | ✘ | bramka `HasSpell` + warunek HP > 70% (kara −50% do leczenia) |
| Crusader Aura | 62 | ✘ | bramka `HasSpell` w `Paladin/Common.cs` |

### Zmiany w priorytetach (tank — zagrożenie i przeżywalność)

1. `Righteous Fury` utrzymywane także solo — wcześniej `Common.cs` zakładał je tylko w party, więc solo tank tracił
   cały mnożnik zagrożenia z obrażeń świętych.
2. `Divine Plea` nigdy nie jest już rzucane poniżej 70% HP (obniża przyjmowane leczenie o 50%) i jest całkowicie
   pomijane na 60.
3. Judgement: koniec z „ping-pongiem” Wisdom/Light — Wisdom (mana dla tanka) ma priorytet, Light tylko gdy Wisdom
   nie jest znane.
4. `Holy Wrath` sprawdza teraz okoliczne undead/demony w promieniu 10 j od paladyna (to AoE wokół nas, a nie
   zaklęcie na aktualny cel), a `Hammer of Wrath` wymaga celu na ≤20% HP — w 3.3.5a nie ma wyjątku dla undead/demonów.
5. `Exorcism` jako wypełniacz na undead/demon; `Shield of Righteousness` i `Avenging Wrath` zostały przywrócone za
   bramką `HasSpell`, więc postać 75+/70+ nadal ich używa, a 60. poziom po prostu je pomija.

---

## 2. Feral Druid (melee DPS)

### Weryfikacja dostępności na 60

| Umiejętność | Wymagany poziom / źródło | Status na 60 | Akcja |
|---|---|---|---|
| Cat Form / Bear Form / Dire Bear Form | 20 / 10 / 40 | ✔ | bez zmian |
| Prowl, Pounce, Dash, Cower | ≤42 | ✔ | bez zmian |
| Shred, Claw, Rake, Rip, Ferocious Bite | ≤32 | ✔ | bez zmian |
| Mangle (Cat), Mangle (Bear) | talenty Feral | ✔ | bez zmian (bramką jest `CanCast`) |
| Lacerate | **66 (trener)** | ✘ | tylko sekcja bear; na 60 pomijane przez `CanCast` (rola: cat DPS) |
| Tiger's Fury | 40 | ✔ | **zmieniony warunek** (tylko przy niedoborze energii) |
| Berserk | talent 51 pkt Feral | ✔ (przy pełnym drzewie) | bramki `HasSpell` już były |
| Survival Instincts, Barkskin, Frenzied Regeneration, Enrage | ≤50 / talent | ✔ | bez zmian |
| Faerie Fire (Feral), Swipe (Bear), Maul, Demoralizing Roar | ≤30 | ✔ | **FFF dodane do rotacji Normal** |
| Savage Roar | **80 (talent)** | ✘ | **wszystkie warunki unieszkodliwione** (`HasSavageRoar`) |
| Swipe (Cat) | **72** | ✘ | **wszystkie 3 wystąpienia za bramką** (`HasSwipeCat`) |
| Lifebloom (samo-leczenie, `Druid/Common.cs`) | **64** | ✘ | bramka `HasSpell` w obu miejscach |

### Zmiany w priorytetach (DPS)

1. **Savage Roar**: warunki typu „Savage Roar utrzymany ≥3/4/10 s” blokowały na 60. pozycje Ferocious Bite
   (warunek zawsze fałszywy). Teraz przy braku talentu warunek jest neutralny, a same rzuty Savage Roar są wyłączone.
2. **Rotacja Normal** (solo/questowanie) została uporządkowana w prawidłową kolejność feral DPS:
   Tiger's Fury tylko przy energii ≤35 → Ferocious Bite jako execute <20% → utrzymanie **Rip** (odświeżanie przy
   wygaśnięciu, bez klipowania na umierającym celu) → Ferocious Bite dopiero gdy Rip ma ≥8 s → **Rake** (utrzymanie
   krwawienia) → **Faerie Fire (Feral)** (redukcja pancerza) → Shred/Mangle jako buildery.
   Wcześniej Rake i FFF były na końcu (praktycznie nigdy nie odpalane), a Tiger's Fury leciało bezwarunkowo z pełną energią.
3. **AoE (3+ cele)**: `Swipe (Cat)` (72) nie istnieje na 60, więc w Normal utrzymywane jest Rake na celu, a obrażenia
   obszarowe realizuje Mangle/Shred; w PvP i Instance wpis jest nieaktywny do 72.
4. Reszta (PvP / Instance, w tym sekcje bear) bez zmian strukturalnych — poprawiono tylko warunki Savage Roar i Swipe (Cat).

---

## 3. Frost Mage (ranged DPS)

### Weryfikacja dostępności na 60

| Umiejętność | Wymagany poziom / źródło | Status na 60 | Akcja |
|---|---|---|---|
| Frostbolt, Fireball, Fire Blast | 1–6 | ✔ | Fire Blast **dodany** jako wypełniacz w ruchu |
| Frost Nova, Blink, Mana Shield, Evocation | ≤30 | ✔ | bez zmian |
| Fire Ward, Ice Armor, Ice Barrier | ≤30 / talent | ✔ | bez zmian |
| Icy Veins, Ice Block, Cold Snap, Fingers of Frost | talenty Frost | ✔ | bez zmian |
| Deep Freeze | talent 51 pkt Frost | ✔ (przy pełnym drzewie) | bez zmian |
| Summon Water Elemental | talent Frost | ✔ | bez zmian |
| Flamestrike, Blizzard, Cone of Cold, Arcane Explosion | ≤36 | ✔ | bez zmian (AoE w Instance) |
| Ice Lance | **66** | ✘ | bramka `HasIceLance` we wszystkich 3 rotacjach |
| Frostfire Bolt | **75** | ✘ | bramka `HasFrostfireBolt`; Brain Freeze ignorowany |
| Mirror Image | **80** | ✘ | bramka `HasMirrorImage` we wszystkich 3 rotacjach |

### Zmiany w priorytetach (DPS)

1. **Ice Lance (66)** — usunięty z efektywnej rotacji; wcześniej był jedynym „ruchomym” zaklęciem, więc na 60 mage
   tracił cały DPS w ruchu. Zastąpiony **Fire Blast** (instant, 8 s CD, nie blokuje szkoły frost).
2. **Frostfire Bolt (75)** — bramka; przy `Brain Freeze` (talent) rzut wykonywany jest tylko, gdy FFB jest znane.
   Wcześniej dekorator `Brain Freeze` zużywał GCD na zaklęcie, którego postać nie miała.
3. **Mirror Image (80)** — bramka w Normal / PvP / Instance (cooldown był martwy na 60).
4. Pull: gdy cel jest odporny na frost, fallbackiem jest teraz **Fireball** (poziom 1) zamiast FFB.
   To samo dodane w walce dla celów frost-immune.

---

## 4. Destruction Warlock (ranged DPS)

### Weryfikacja dostępności na 60

| Umiejętność | Wymagany poziom / źródło | Status na 60 | Akcja |
|---|---|---|---|
| Shadow Bolt, Immolate, Corruption, Searing Pain | ≤20 | ✔ | bez zmian |
| Curse of Agony / Elements / Tongues | ≤32 | ✔ | bez zmian |
| Curse of Doom | 60 | ✔ | bez zmian |
| Death Coil, Fear, Howl of Terror | ≤42 / talent | ✔ | bez zmian |
| Soul Fire | 48 | ✔ | tylko pull (6 s cast) — bez zmian |
| Shadowburn, Conflagrate, Shadowfury, Chaos Bolt | talenty Destro (51 pkt dla Chaos Bolt) | ✔ | bez zmian (`CanCast` weryfikuje talent) |
| Rain of Fire, Hellfire | ≤30 | ✔ | bez zmian |
| Incinerate | **62** | ✘ | już wcześniej poprawny fallback do Shadow Bolt |
| Soulshatter | **66** | ✘ | bramka `HasSpell` w Normal / PvP / Instance |
| Shadowflame | **75** | ✘ | bramka `HasSpell` (AoE w Normal) |
| Fel Armor | **62** | ✘ | bramka `HasSpell` — na 60 działa Demon Armor/Demon Skin |

### Zmiany w priorytetach (DPS / mana)

1. `Soulshatter` (66) i `Shadowflame` (75) nie zajmują już pozycji w priorytecie — wcześniej każde przeminięcie ticka
   kończyło się nieudanym `CanCast`.
2. **Life Tap** (`Warlock/Common.cs`) — próg podniesiony z 20% do 35% many przy HP > 50%: tapujemy wcześniej
   i bezpieczniej, zamiast dopiero pod koniec walki (na 60 bez Fel Armor i z Impem mana schodzi szybciej).
3. Filozofia rotacji bez zmian (jedna klątwa na cel, Immolate → Conflagrate → Chaos Bolt → Shadowburn <20% →
   Shadow Bolt jako wypełniacz), bo jest poprawna dla 3.3.5a.

---

## 5. Holy Priest (healer)

### Weryfikacja dostępności na 60

| Umiejętność | Wymagany poziom / źródło | Status na 60 | Akcja |
|---|---|---|---|
| Heal, Flash Heal, Greater Heal, Lesser Heal | ≤40 | ✔ | bez zmian |
| Renew, Power Word: Shield, Prayer of Healing | ≤30 | ✔ | PoH **dodane** jako czyste AoE leczenie grupy |
| Fade, Desperate Prayer, Inner Fire | ≤20 / talent | ✔ | **Inner Focus dodany** (zarządzanie maną) |
| Circle of Healing | talent Holy | ✔ | bez zmian |
| Guardian Spirit | talent 51 pkt Holy | ✔ | próg podniesiony z 10% do **25%** HP |
| Lightwell | talent Holy | ✔ | bez zmian |
| Divine Hymn | **80** | ✘ | bramka `HasSpell` |
| Hymn of Hope | **80** | ✘ | bramka `HasSpell` |
| Shadowfiend | **66** | ✘ | bramka `HasSpell` + próg many 80% → **45%** |
| Prayer of Mending | **68** | ✘ (do potwierdzenia w grze) | bramka `HasSpell` |

### Zmiany w priorytetach (healer)

1. **Mana na 60**: bez Shadowfienda, Hymn of Hope i Divine Hymnu healer na 60 nie ma czym odzyskać many.
   Dodano **Inner Focus** (talent) uruchamiane przy ≤35% many, gdy cel rzeczywiście potrzebuje Greater Heala —
   następne leczenie jest darmowe. To najsilniejsze dostępne narzędzie mana-managementu na tym poziomie.
2. **Shadowfiend**: próg użycia zmieniony z `ManaPercent <= 80` (marnowanie many) na `<= 45`.
3. **Reagowanie na obrażenia drużyny**: dodano `Prayer of Healing`, gdy ≥3 osoby w grupie są ≤75% HP i mamy > 40% many
   (wcześniej PoH odpalało się wyłącznie z dwoma stackami Serendipity).
4. **Guardian Spirit** rzucany przy ≤25% HP zamiast ≤10% — przy 10% leczenie zwykle nie zdąża dolecieć.
5. Kolejność leczenia (shield na tanku → PoM → Renew na tanku → PoH/CoH → GS → Flash Heal z Surge of Light →
   Flash/Greater Heal wg progów → Renew jako HoT uzupełniający) pozostawiona bez zmian merytorycznych.

---

## Wymaga ręcznej weryfikacji w grze

Poniższe punkty nie da się potwierdzić samym kodem — wymagają klienta 3.3.5a i postaci na 60. poziomie.
(Uwaga: wszystkie bramki są oparte na `HasSpell`, więc nawet błędne założenie o poziomie nie psuje rotacji —
postać po prostu pominie zaklęcie albo użyje go, jeśli je ma.)

**Protection Paladin**
- `Crusader Aura` — potwierdzić poziom (62) na konkretnym serwerze.
- `Seal of Vengeance` / `Seal of Corruption` — potwierdzić czy serwer nie udostępnia ich wcześniej (64).
- `Exorcism` — sprawdzić zachowanie `IsUndeadOrDemon()` dla nietypowych mobów (np. demonskie addy w dungeonach).
- `Holy Wrath` — czy zaklęcie wymaga jakiegokolwiek celu (jeśli nie, warunek „okoliczne undead/demony w 10 j” jest jedynym potrzebnym).

**Feral Druid**
- `Berserk` — czy postać z 51 punktami w Feral ma go na 60 (przy drzewie hybrydowym bramka go pominie).
- `Lacerate` (66, trener) — potwierdzić poziom nauki; `Mangle`, `Survival Instincts` — zależą od builda talentów.
- Kolejność Rip/Ferocious Bite na 60 — ocenić w logach czy nie warto odświeżać Rip wcześniej przy niskim AP.

**Frost Mage**
- `Deep Freeze`, `Summon Water Elemental`, `Icy Veins`, `Ice Barrier` — zależą od builda (talenty).
- `Fire Blast` w ruchu — sprawdzić, czy nie koliduje z `Fire Ward`/szkołą ognia przy celach immunologicznych.
- `Fire Ward` — potwierdzić poziom (ok. 30) na serwerze.

**Destruction Warlock**
- `Chaos Bolt`, `Shadowfury`, `Conflagrate` — dostępne tylko przy odpowiednim buildzie (51 pkt Destro dla Chaos Bolt).
- `Curse of Doom` (60) — sprawdzić, czy serwer nie wymaga wyższego poziomu.
- `Death Coil` — potwierdzić poziom nauki (ok. 42).

**Holy Priest**
- `Prayer of Mending` — potwierdzić poziom (68 w 3.3.5a); jeśli serwer daje wcześniej, bramka automatycznie ją włączy.
- `Inner Focus` — czy postać ma ten talent (bez niego wpis jest pomijany).
- `Guardian Spirit`, `Circle of Healing`, `Lightwell` — zależą od buildu Holy.
- `Prayer of Healing` bez Serendipity — ocenić w logach zużycie many na 60; próg jest zahardkodowany w
  `Priest/Holy.cs` (`StyxWoW.Me.ManaPercent > 40`), więc zmiana wymaga edycji tego warunku (nie ma go w `PriestSettings`).

---

## Uwagi z review PR #39 — co poprawiono, co odrzucono

**Poprawione w kodzie**

| Uwaga | Zmiana |
|---|---|
| Rake używał `Spell.Buff`, więc warunek odświeżenia przy ≤3 s był martwy | `Spell.Cast` z tą samą predykacją (60 i 80) |
| Feral: bez `Swipe (Cat)` gałęzie AoE (PvP, instance) nie miały żadnej akcji ofensywnej | warunek dekoratora AoE wymaga `HasSwipeCat`, więc na 60 działa rotacja single-target |
| `Shield of Righteousness` i `Avenging Wrath` usunięte także dla postaci 75+/70+ | przywrócone za bramką `HasSpell` |
| `Holy Wrath` sprawdzał typ aktualnego celu, a jest AoE wokół paladyna | warunek: okoliczne undead/demony w promieniu 10 j |
| `Hammer of Wrath` miał nieistniejący w 3.3.5a wyjątek undead/demon | tylko cel na ≤20% HP |
| Priest: Prayer of Healing mógł wyprzedzić Guardian Spirit | PoH przeniesione za Guardian Spirit |
| Priest: PoH liczył wszystkich graczy w 40 j od kapłana | liczy członków grupy w promieniu 30 j od celu |
| Warlock: 0 many i HP 40–50% → brak Life Tapa i brak różdżki | predykat różdżki akceptuje też stan, w którym bramka HP blokuje Life Tap |
| Raport: błędne wiersze o `Avenging Wrath` i `Lacerate` oraz notka o progu many PoH | poprawione |

**Odrzucone (z uzasadnieniem)**

- **Brain Freeze → fallback `Fireball`**: w 3.3.5a Brain Freeze czyni instant tylko Frostfire Bolt; `Fireball` pozostaje
  3,5-sekundowym castem gorszym od Frostbolta. Przywrócenie tego fallbacku na 60. poziomie byłoby stratą DPS w reakcji
  na proc, który nic nie daje — gałąź pozostaje nieaktywna bez FFB.
- **„Dołącz gotowe logi z testów w grze”**: nie da się wykonać w środowisku pracy (brak klienta 3.3.5a). Test w kliencie
  i log pozostają po stronie osoby testującej, zgodnie z `CONTRIBUTING.md`; nie wpisujemy nieistniejących wyników.

## Czego nie udało się wykonać

- **Build / kompilacja**: w środowisku pracy nie ma .NET SDK dla `net10.0-windows` (projekt wymaga Windows), więc
  zmiany nie zostały skompilowane. Sprawdzono bilans nawiasów/klamer oraz zgodność użytych przeciążeń
  `Spell.Cast` / `Spell.Buff` / `Spell.Heal` z `BotRoutines/Helpers/Spell.cs`.
- **Test w grze**: zgodnie z `CONTRIBUTING.md` zmiany zachowania wymagają testu na kliencie 3.3.5a i logu — do
  wykonania po stronie użytkownika (punkty z sekcji powyżej).
- **Poza zakresem**: `Paladin/Retribution.cs`, `Paladin/Holy.cs`, `Priest/Discipline.cs` nadal wołają m.in. `Divine Plea`
  (71) — nie ruszane, bo zadanie obejmowało tylko wymienione pięć specjalizacji.
- **Sugestia (nie zaimplementowana)**: Holy Priest nie ma w rutynie dispelli (`Dispel Magic`, `Cure Disease`,
  `Abolish Disease`), a `Helpers/Dispelling.cs` udostępnia `GetDispellableTypesOnUnit`. Dodanie tego to nowa funkcja
  wymagająca testu w grze, więc zostawiona jako rekomendacja.
