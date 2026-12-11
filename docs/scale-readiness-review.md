# Przegląd frameworka pod wdrożenie na 80 mikroserwisów

> **Language note:** this page is in Polish — it is the review that started the 0.9.0 work, kept as
> it was delivered. Everything it led to is documented in English:
> [Service catalog and customer profiles](framework/catalog-and-profiles.md),
> [Running at scale](scaling.md), [CHANGELOG](../CHANGELOG.md).

Przegląd odpowiada na pytanie: *czy framework da się wdrożyć w firmie, która ma ok. 80 mikroserwisów
i konfiguruje każdego klienta pod inny zestaw serwisów, i czy README do tego wystarcza?*

- [Werdykt](#werdykt)
- [Status wdrożenia zaleceń](#status-wdrożenia-zaleceń) — co zostało zrobione po przeglądzie
- [Odpowiedzi na pytania otwarte](#odpowiedzi-na-pytania-otwarte)
- [Treść przeglądu](#treść-przeglądu) — stan repozytorium **sprzed** zmian

---

## Werdykt

README wystarczało jako wizytówka dema, ale nie do wdrożenia w opisanym scenariuszu. Sam framework
był porządnie zrobiony dla jednego produktu z kilkoma serwisami. Do skali 80 serwisów i profili
klientów brakowało mu kilku mechanizmów, a generator wywracał się na nietypowych kontraktach.

## Status wdrożenia zaleceń

Wszystkie punkty z listy „Proponowana kolejność” zostały wdrożone w wersji 0.9.0. Tabela pokazuje,
co odpowiada na które ustalenie i gdzie jest to opisane. Odnośniki do linii kodu w treści przeglądu
dotyczą stanu sprzed zmian.

### P0

| Ustalenie | Co zrobiono | Dokumentacja |
|---|---|---|
| 1. Brak pojęcia „profil klienta” | `TEST_PROFILE=<klient>` ładuje `profiles/<klient>.json`. `[RequiresServices("A", "B")]` na fixture, teście lub assembly: serwis spoza profilu daje **Skipped z powodem**, nie Failed; nazwa spoza katalogu to błąd konfiguracji, nie skip. Każdy serwis staje się też kategorią NUnit (`--filter TestCategory=OrderService`). `Services:<Nazwa>:Enabled=false` usuwa serwis z przebiegu. Brak pliku profilu przerywa przebieg, brak nakładki środowiska jest wypisany w logu źródeł konfiguracji. | [catalog-and-profiles.md](framework/catalog-and-profiles.md) |
| 2. Rejestr serwisów rozsiany po plikach | Jeden `services.catalog.json`, z którego czytają testy .NET (najniższa warstwa konfiguracji), generator C# (`"catalog"` w `generator.json`), narzędzia Python (`"catalog"` w `openapi-tools.json`) i skrypty odświeżania kontraktów. `Profile:BaseUrlTemplate` z `{service}`, `{key}`, `{tenant}`, `{profile}` zastępuje 80 linii URL-i na klienta. | [catalog-and-profiles.md](framework/catalog-and-profiles.md) |
| 3. Uwierzytelnianie jedno i globalne | Uwierzytelnianie per serwis (`Services:<Nazwa>:Authentication`), nagłówki domyślne globalne i per serwis, nagłówek tenanta (`Tenant:HeaderName`/`Value`, `WithTenant()`, `WithoutTenant()`), correlation id, timeout, retry, TLS i certyfikat klienta per serwis. OAuth2 potrafi wskazać serwis wydający tokeny (`OAuth2:Service` + `TokenPath`), więc endpoint tokenów podąża za profilem. `AsIdentity()` używa skonfigurowanego nagłówka i schematu. `WithoutAuth()` nie woła już providera. | [authentication.md](framework/authentication.md), [core.md](framework/core.md) |
| 4. Generator nie przeżyje realnych kontraktów | OpenAPI 3.1 i YAML są sprowadzane do 3.0; `default`/`4XX` nie wywracają generatora; brak pliku kontraktu to exit 1; brak `operationId` daje poprawne nazwy; `allOf` jest spłaszczane; nazwy właściwości są poprawnymi identyfikatorami C# (zgodnie z NSwag albo PascalCase); `pattern`, `minLength`, `maxLength`, `minimum`, `maximum` wpływają na wartości domyślne; rekurencja jest przerywana; `security: []` oznacza operację anonimową; parametry ścieżki są scalane; body inline daje ostrzeżenie. Typy CLR są konfigurowalne (`typeMappings`). Heurystyki sklepu wyszły z generatora do `builders.defaults`. Dodano `--check`, `--strict`, `--service`, `normalize`. Warstwa ma 84 testy jednostkowe i fixture z „brudnymi” kontraktami. | [generators.md](framework/generators.md) |
| 5. Brak modelu dystrybucji | Pakiety NuGet `ApiTestFramework.Core`, `.Contracts`, `.OpenApi` oraz narzędzie `dotnet tool` `apitest-gen` (`ApiTestFramework.Generator.Cli`), wspólna wersja w `framework/Directory.Build.props`, centralne wersje zależności (`Directory.Packages.props`), workflow wydania, CHANGELOG. | [scaling.md](scaling.md), [ci.md](ci.md) |

### P1

| Ustalenie | Co zrobiono |
|---|---|
| Równoległość | Lista cleanupów jest per test (bezpieczna dla `ParallelScope.Fixtures` i `Children`), jest `OnFixtureSetUpAsync()`. Przepis i ograniczenia: [scaling.md](scaling.md#parallel-execution). |
| Brak preflightu | `ServicePreflight.RunAsync()` z trybami `Off`, `Report`, `Skip`, `Fail` (`Preflight:Mode`). |
| Wersje kontraktów | Katalog trzyma kontrakt per wersja (`Contracts: { "2.1": "..." }`), profil ustawia `Services:<Nazwa>:Version`, walidacja kontraktu wybiera plik dla wdrożonej wersji, `[RequiresServiceVersion]` pomija testy spoza zakresu. `tools/contract_drift.py` porównuje żywy swagger z commitowanym; CI zapisuje wynik. |
| Ścieżka DTO, serializer | Sekcja `Serialization` (`EnumsAsStrings`, `IgnoreNullValues`, `NamingPolicy`), `ApiJson.Configure(...)` i `ApiClientOptions.JsonOptions` per klient. Konfiguracje NSwag dema generują teraz DTO dla System.Text.Json, a skrypty nie przekazują już argumentu `/runtime:Net80`, który NSwag 14 odrzuca (sprawdzone z NSwag 14.8.0). Demo nadal kompiluje ręcznie pisane DTO. |
| Allure | Sekrety są maskowane domyślnie (`Reporting:MaskSecrets`), listy `SensitiveHeaders`/`SensitiveFields`, `Attachments=All|OnFailure|None`, `MaxBodyChars`. |
| CI nie jest reużywalne | Reużywalny workflow `.github/workflows/api-tests.yml` (profil, środowisko, filtr, sekret z plikiem `.env`), zadanie `profiles` z macierzą klientów, bramka „generated code is up to date” oparta o `--check`, Jenkins z parametrami `PROFILE`, `FILTER`, `AGENT_LABEL`. |
| Narzędzia Python | Czytają katalog i profil (`--profile`, `--service`), smoke runner ma tryb `--read-only`, nagłówek tenanta i tryby auth `StaticToken`, `ApiKey`, `OAuth2ClientCredentials`. Konfiguracja nie odwołuje się do dema, są testy jednostkowe w `tools/tests`. Kontrakt YAML daje czytelny błąd ze wskazaniem konwersji (`apitest-gen normalize`) zamiast tracebacku — narzędzia nadal czytają tylko JSON. Opis: [python-tooling.md](framework/python-tooling.md). |
| Podatna zależność | `Microsoft.OpenApi.Readers` 1.6.31 (pierwsza wersja bez GHSA-7pxr-59rr-hqj2 to 1.6.30). Build nie zgłasza NU1903. |
| Cleanup | `CleanupFailureMode=Log|Warn|Fail`; nieudane sprzątanie trafia do raportu jako załącznik „CLEANUP FAILURES”. |

### P2

| Ustalenie | Co zrobiono |
|---|---|
| Komunikat `TokenProvider` odwołuje się do dema | Komunikat jest neutralny. |
| Segmenty ścieżki bez enkodowania, query bez powtórzeń | `WithPathSegment` enkoduje wartość (jest przeciążenie bez enkodowania), `AddQueryParameter` pozwala powtarzać nazwę. |
| Retry bez 429 i `Retry-After` | 429 jest ponawiane, `Retry-After` jest honorowany do `MaxRetryAfterSeconds`; `WithoutRetry()` wyłącza ponawianie dla jednego żądania. |
| Scaffoldy ze znacznikiem czasu, bez kategorii serwisu | Znacznik usunięty, scaffold ma `[RequiresServices("<Serwis>")]`. |
| Skrypty tylko `.ps1`/`.bat` | Dodane `regenerate-all.sh`, `refresh-swagger.sh`, `generate-clients.sh`. |
| Skille, `AGENTS.md`, instrukcje Copilota ze ścieżkami dema | Rozdział „Removing the example” w [tutorialu, rozdz. 10](tutorial/10-adopt-for-your-product.md) wymienia te pliki. |
| Jenkinsfile na kontrolerze | Agent wybierany parametrem `AGENT_LABEL` (domyślnie nadal `built-in`). |

### README i dokumentacja

| Ustalenie | Co zrobiono |
|---|---|
| Status i ograniczenia | README: wersja, status, sekcja „Limitations”. |
| Wymagania | README: pełna lista (.NET 8, Docker, Python, PowerShell, NSwag, Allure CLI, k6) z podziałem na wymagane i opcjonalne. |
| Konfiguracja | README: `.env`, `TEST_ENVIRONMENT`, `TEST_PROFILE`, uruchamianie podzbioru testów. |
| Wdrożenie w skali | Nowa strona [scaling.md](scaling.md): topologia repo, własność testów, katalog, profile, CI per klient, polityka danych testowych, równoległość. |
| Błędy w rozdziale 10 | Poprawione: CI, zdanie o `tools/`, snippet csproj, pełny wariant NuGet. |
| Zarządzanie | `CONTRIBUTING.md`, `SECURITY.md`, `CHANGELOG.md`, szablon `.github/CODEOWNERS`. |

### Czego nie zrobiono

- **Brak osobnego providera dla każdego IdP.** Dedykowany serwis autoryzacji jest obsługiwany przez
  `OAuth2ClientCredentials` (z `OAuth2:Service`) albo przez `SessionToken` wypełniany w `GlobalSetup`.
  Inne przepływy (np. authorization code) wymagają własnej implementacji `IAuthenticationProvider`.
- **DTO nadal nie są generowane przez framework.** Powstają z NSwag albo ręcznie; builder musi
  trafić w ich typy (`typeMappings`, `propertyNaming`).
- **Stan statyczny pozostał.** `TokenProvider`, `AuthenticationContext`, `ContainerProvider`,
  `ContractValidation` są wspólne dla procesu — jeden proces testowy obsługuje jeden profil klienta.
  Wielu klientów to wiele przebiegów (macierz w CI), nie wątki.
- **Workflowy GitHub Actions, Jenkinsfile i skrypty PowerShell** zostały zmienione, ale w ramach tej
  pracy nie dało się ich uruchomić lokalnie; weryfikuje je dopiero przebieg CI.

## Odpowiedzi na pytania otwarte

| Pytanie | Odpowiedź | Konsekwencja w projekcie |
|---|---|---|
| Czy klienci mają różne wersje tych samych serwisów? | Tak | Kontrakty per wersja w katalogu, wersja w profilu, `[RequiresServiceVersion]`. |
| Czy jest jeden schemat auth i nagłówek tenanta? | Tak — dedykowany serwis autoryzacji i nagłówek tenanta | `OAuth2:Service`/`TokenPath`, sekcja `Tenant`, nagłówek tenanta dołączany także do żądania o token. |
| Jeden zespół QA w jednym repo czy zespoły serwisów? | Tak (oba warianty) | Wspierane są oba modele: mono-repo z `CODEOWNERS` oraz pakiety NuGet dla zespołów serwisów. |
| Czy testy mogą zapisywać dane w środowiskach klientów? | Tak | Profil read-only nie jest wymagany; smoke runner ma mimo to `--read-only`, a `CleanupFailureMode` pilnuje sprzątania. |

---

## Treść przeglądu

Poniżej przegląd w brzmieniu, w jakim został przekazany. Opisuje repozytorium przed zmianami.

### Co sprawdzono

- **Build:** `dotnet build ApiTestFramework.sln` dawał 0 błędów i 2 ostrzeżenia (oba NU1903, patrz P1).
- **Testy frameworka:** 72/72 zielone.
- **Generator i narzędzia Python:** uruchomione na własnym kontrakcie z typowymi cechami prawdziwych
  serwisów (brak `operationId`, `allOf`, `uuid`, snake_case, `default`/`4XX`, YAML, OpenAPI 3.1).
- **Nie uruchamiano:** stacku Docker ani zestawu `DemoShop.Tests`.

### P0 – blokery dla scenariusza

#### 1. Brak pojęcia „profil klienta = zestaw serwisów”

- **Brak serwisu kończy się błędem, nie pominięciem.** Serwis bez `BaseUrl` jest po cichu pomijany
  (`ApiClientModule.cs:33`), a klasa kroków wywraca się na `ResolveNamed` w konstruktorze. Każdy test
  takiego fixture'a jest wtedy raportowany jako failed. U klienta z 35 z 80 serwisów oznacza to setki
  czerwonych testów.
- **Brak selekcji testów po serwisach.** Jedyny mechanizm to `--filter "FullyQualifiedName~..."`.
  Flow e2e przez kilka serwisów nie ma jak zadeklarować, czego wymaga.
- **Nakładka nie potrafi usunąć serwisu.** `appsettings.test.{env}.json` i zmienne `TEST_…` tylko
  scalają klucze. Komentarz w `.env.example:45` („indexes replace the whole list”) jest nieprawdziwy.
- **Pułapka z plikiem nakładki.** Jest opcjonalny i szukany obok assembly, a csproj kopiuje tylko
  `appsettings.test.json`. Literówka w `TEST_ENVIRONMENT` albo nieskopiowany plik oznacza ciche
  testowanie `localhost`.

Rekomendacja: profil klienta jako pierwszorzędny byt (`TEST_PROFILE=customer-a`) plus atrybut wymagań
na testach.

```csharp
[RequiresServices("Orders", "Billing")]   // brak w profilu => Skipped z powodem, nie Failed
public class InvoiceAfterOrderTests : BaseTest { ... }
```

#### 2. Rejestr serwisów jest rozsiany po wielu plikach

Dodanie serwisu wymaga wpisu w każdym z tych miejsc, pod identyczną nazwą:

- `appsettings.test.json` → `Services`
- `appsettings.test.json` → `ContractValidation.Specs`
- `generator.json`
- `openapi-tools.json`
- `refresh-swagger.ps1`
- konfiguracja NSwag i `generate-clients.bat`
- `.env.example`, workflow CI, Jenkinsfile

Przy 80 serwisach to gwarantowany dryf. Potrzebny jest jeden katalog serwisów, z którego czytają
runtime, generator i narzędzia. Przyda się też szablon URL (np.
`https://{service}.{customer}.example.com`), żeby nie utrzymywać 80 linii na klienta.

#### 3. Uwierzytelnianie jest jedno i globalne

- **Jeden provider na proces** (`AuthenticationContext.cs:16`), z jednym `Scope`/`Audience` dla
  OAuth2. Nie da się ustawić auth per serwis.
- **`ServiceConfig` ma tylko `Name` i `BaseUrl`.** Brak nagłówków domyślnych (np. `X-Tenant-Id`,
  correlation id), timeoutu, retry, certyfikatów czy TLS per serwis.
- **`AsIdentity()` zawsze wysyła `Authorization: Bearer`** (`RequestBuilder.cs:200`), ignorując
  skonfigurowane `HeaderName`/`Scheme`.
- **Provider jest wołany nawet przy `WithoutAuth()`** (`RequestBuilder.cs:191`). Awaria endpointu
  tokenów wywróci też testy anonimowe.

#### 4. Generator nie przeżyje realnych kontraktów

Potwierdzone uruchomieniem:

| Wejście | Efekt |
|---|---|
| OpenAPI 3.1 | nieobsłużony wyjątek, crash |
| `default` + `4XX` w jednej operacji | crash (`OpenApiSpecLoader.cs:52`, duplikat klucza 0) |
| Brak pliku swagger | `SKIPPED` i exit code 0, więc CI nie zauważy literówki |
| Brak `operationId` (domyślne w Swashbuckle) | `Get_api_v1_invoices_{invoiceId}_ReturnsOk`, niepoprawny identyfikator C# |
| Schemat przez `allOf` | pusty builder („schema has no properties”) |
| Właściwość `billing-address` | `_instance.Billing-address = …`, nie kompiluje się |
| Właściwość `customer_name` | `Customer_name` |
| `format: uuid` / `date` | `string` z `Faker.Lorem.Word()` |
| `number` (double) | zawsze `decimal` |
| `pattern`, `minLength`, `maxLength` | ignorowane |
| Schemat rekurencyjny z polem wymaganym | builder tworzy sam siebie w konstruktorze (nieskończona rekurencja) |
| Odpowiedź `default` | test `…_ReturnsStatus0` |
| `security: []` na operacji | ignorowane, powstaje test 401 dla anonimowego `/health` |
| Parametry na poziomie ścieżki, inline body | ignorowane |

Dwie rzeczy pogarszają sprawę:

- **Heurystyki domeny sklepu są zaszyte w generatorze** (`BuilderScaffolder.cs:240-259`: Product,
  stock, category, `role → "User"`). Nie da się ich skonfigurować.
- **Warstwa generatorów nie ma testów jednostkowych.** Jedyną siatką jest porównanie wyniku dla dema
  w CI.

#### 5. Brak modelu dystrybucji

- Nie ma metadanych pakietów (`PackageId`, wersji, `PackAsTool`), changeloga, procesu wydawania ani
  centralnego zarządzania wersjami pakietów.
- Wariant „Internal NuGet” w rozdziale 10 to jedna linijka. Pomija `Contracts`, CLI generatora
  i narzędzia Python.
- Przy wielu zespołach kopiowanie repo skończy się forkami.

### P1 – ważne

- **Równoległość.** Fixture'y biegną sekwencyjnie, stan jest statyczny i nie ma przepisu na
  `ParallelScope.Fixtures`. `BaseTest` trzyma listę cleanupów w polu instancji (`BaseTest.cs:22,65`),
  więc `ParallelScope.Children` ją zepsuje. `OnFixtureSetUp` jest tylko synchroniczne.
- **Brak preflightu.** Jeden leżący serwis daje lawinę błędów nieodróżnialnych od defektów produktu.
- **Wersje kontraktów.** Jest jeden commitowany swagger na serwis, odświeżany ręcznie skryptem
  PowerShell. CI zapisuje żywy swagger jako artefakt, ale go nie porównuje. Jeśli klienci mają różne
  wersje serwisów, model „jeden kontrakt na HEAD” nie wystarczy.
- **Ścieżka DTO jest nietestowana.** Demo używa ręcznie pisanych DTO, co przy 80 serwisach odpada.
  Konfiguracje NSwag mają `jsonLibrary: NewtonsoftJson`, a RestSharp deserializuje przez
  System.Text.Json. Serializera w `ApiClient` nie da się skonfigurować (`ApiClient.cs:37-43`), więc
  np. enumy jako stringi będą problemem.
- **Allure.** Każdy request i response jest załączany w całości, z pełnym nagłówkiem `Authorization`
  (udokumentowane, ale bez maskowania i bez limitu). Raport jednoplikowy z tysięcy testów będzie
  ogromny i będzie zawierał tokeny.
- **CI nie jest reużywalne.** Rozdział 10 każe zmienić tylko blok `env`, a `tests.yml` ma na sztywno
  `examples/` (linie 79, 83, 167, 179) i porty dema. Po przeniesieniu testów bramka „generated code is
  up to date” przechodzi, niczego nie sprawdzając, a raport Allure znika. Brak też macierzy per klient.
- **Narzędzia Python.**
  - Auth działa tylko przez odkrywanie `register`/`login` i Bearer.
  - Smoke runner wykonuje POST/PUT/DELETE na wszystkich endpointach, bez trybu read-only. To groźne na
    środowisku klienta.
  - Obsługują tylko JSON; YAML kończy się tracebackiem.
  - `DEFAULT_CONFIG` wskazuje na demo (`openapi_common.py:83`), wbrew regule zależności.
- **Podatna zależność.** `Microsoft.OpenApi.Readers 1.6.14` ma zgłoszoną podatność high
  (GHSA-7pxr-59rr-hqj2). Skanery w firmie to wychwycą.
- **Cleanup.** Nieudane sprzątanie jest tylko logowane (`BaseTest.cs:83`), więc osierocone dane
  w środowiskach klientów kumulują się po cichu.

### P2 – drobniejsze

- `TokenProvider.cs:50` odwołuje się w komunikacie do `AuthServiceSteps`, czyli do dema.
- Segmenty ścieżki nie są URL-enkodowane, a parametry query nie mogą się powtarzać
  (`RequestBuilder.cs:16,212`).
- Retry nie obsługuje 429 ani `Retry-After`.
- Scaffoldy mają znacznik czasu (szum w diffach przy 80 serwisach) i nie mają kategorii serwisu.
- Skrypty regeneracji są tylko w `.ps1`/`.bat`.
- Skille, `AGENTS.md` i instrukcje Copilota mają na sztywno ścieżki dema. Rozdział „Removing the
  example” o tym nie wspomina.
- Jenkinsfile działa na kontrolerze (`built-in`).

### README i dokumentacja – czego brakuje

- **Status i ograniczenia:** wersja, dojrzałość oraz sekcja „Limitations” (jeden provider auth,
  sekwencyjnie, OpenAPI 3.0, stan statyczny).
- **Wymagania:** README podaje tylko .NET 8 i Docker. Python, PowerShell, NSwag, Allure CLI i k6 są
  dopiero w tutorialu.
- **Konfiguracja:** README nie wspomina o `.env`, `TEST_ENVIRONMENT` ani o uruchamianiu podzbioru
  testów.
- **Wdrożenie w skali:** brak rozdziału o topologii repo, własności testów między zespołami, katalogu
  serwisów, profilach klientów, CI per klient i polityce danych testowych.
- **Błędy w rozdziale 10:**
  - blok `env` w CI nie wystarcza;
  - zdanie „Nothing in tools/ references the example” jest nieprawdziwe;
  - snippet csproj nie kopiuje nakładek;
  - wariant NuGet jest niekompletny.
- **Zarządzanie:** brak CONTRIBUTING, CODEOWNERS, changeloga i krótkiego podsumowania bezpieczeństwa
  (sekrety, tokeny w raportach).

### Proponowana kolejność

1. Katalog serwisów, profil klienta i `[RequiresServices]` ze skipem.
2. Utwardzenie generatora na 5–10 prawdziwych kontraktach firmy, z testami jednostkowymi.
3. Konfiguracja per serwis: auth, nagłówki, serializer.
4. Pakiety NuGet i `dotnet tool` z wersjonowaniem.
5. Reużywalny workflow CI z macierzą klientów, preflight i maskowanie w Allure.
6. Aktualizacja README i rozdziału 10.

### Pytania, które zmieniają projekt

- **Czy klienci mają różne wersje tych samych serwisów?** Jeśli tak, potrzebne jest wersjonowanie
  kontraktów per profil.
- **Czy jest jeden IdP i schemat auth dla wszystkich serwisów, i czy jest nagłówek tenanta?** Od tego
  zależy zakres punktu 3.
- **Czy testy ma utrzymywać jeden zespół QA w jednym repo, czy zespoły serwisów?** To rozstrzyga
  między mono-repo a NuGetem.
- **Czy testy mogą zapisywać dane w środowiskach klientów?** Jeśli nie, potrzebny jest profil
  read-only.
