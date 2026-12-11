# Raport de conformitate — Data Warehouse / PAD

Data verificării: 5 noiembrie 2026.

**Audit inițial, anterior remedierilor.** Constatările de mai jos descriu versiunea inițială. Starea după corecții și verificările actuale sunt documentate în [remedieri-verificare.md](/home/valic/UTM/PAD/LAB3_PAD/docs/remedieri-verificare.md).

## Verdict

Proiectul îndeplinește cerințele de bază pentru nivelul 5 din `Data Warehouse.txt` și implementează mecanismele principale cerute pentru nivelul 8. Verificările efective în Docker confirmă CRUD, JSON/XML, distribuirea Round-Robin, descoperirea serviciilor, cache cu expirare, prioritate și failover MongoDB.

Nu se poate declara conformitate integrală: există defecte reproductibile în izolarea rutării interne și în alegerea formatului răspunsurilor din cache; bonusul circuit breaker este realizat doar parțial față de formularea din TXT; conformitatea literală cu modelul thread-per-request din PDF lipsește. Kubernetes este furnizat ca manifeste, fără o demonstrație de rulare pe un cluster.

Acesta este un audit, nu o evaluare oficială sau o garanție a notei. Nu am modificat implementarea.

## Surse și interpretare

- [Data Warehouse.txt](/home/valic/UTM/PAD/LAB3_PAD/Data%20Warehouse.txt): cerințe de bază, nivelul 8 și bonusuri.
- [PAD_SarcinaLab2_WebProxy.pdf](/home/valic/Downloads/PAD_SarcinaLab2_WebProxy.pdf): document de **laborator 2**, cu 4 pagini. Repository-ul se prezintă drept laboratorul 3. Le-am evaluat separat; această diferență de numerotare nu demonstrează singură o problemă tehnică.
- Codul, configurațiile și testele existente în repository; README-ul a fost tratat ca descriere de verificat, nu ca dovadă că funcțiile merg.

Instrucțiunile din documente au fost folosite drept criterii de comparație. Nu le-am tratat ca solicitări de a modifica proiectul sau de a instala alte tehnologii.

## 1. Cerințele din Data Warehouse.txt

| Cerință | Verdict | Dovezi și limite |
|---|---|---|
| REST API care comunică cu baza de date | Îndeplinită | ASP.NET Core Controllers și `MongoWarehouseRepository`; CRUD verificat prin gateway. |
| Bază de date NoSQL | Îndeplinită | MongoDB document store, colecția `warehouse.sales`. |
| JSON sau XML pentru API | Îndeplinită | Sunt implementate ambele formate. |
| Full CRUD | Îndeplinită | POST 201, GET 200, PUT 200, DELETE 204, GET după ștergere 404, verificate efectiv. |
| Fără verbe în path-urile CRUD | Îndeplinită | `/api/sales`, `/api/sales/{id}`; `/api/sales/reports` este tot substantiv. Numele metodelor C# nu sunt path-uri. |
| Trei API-uri, fiecare cu propria bază | Îndeplinită | `api-1`, `api-2`, `api-3`, cu replica sets distincte `rs0`, `rs1`, `rs2`. |
| Sharding | Îndeplinită pentru configurația cu 3 shard-uri | FNV-1a pe ID și redirecționare către proprietar; cele 12 date seed au fost distribuite 3/4/5. Este sharding implementat în aplicație, nu un cluster MongoDB cu `mongos`. |
| Gateway unic pentru client | Îndeplinită pe fluxul normal | Ocelot pe portul 8000; API-urile nu au porturi publicate în Compose. Headerul intern acceptat de la client produce însă defectul F1 de mai jos. |
| Conectare automată / service discovery | Îndeplinită la pornire | Înregistrare automată în Consul, inclusiv tag de shard. Trei servicii sănătoase observate efectiv. |
| Health checks și eliminarea API-ului căzut | Îndeplinită în scenariul testat | După oprirea `api-2`, Consul a păstrat doar `api-1` și `api-3` ca sănătoase; gateway-ul a alternat între acestea. |
| Round-Robin | Îndeplinită | Șase cereri fără cache: `api-2 → api-3 → api-1 → api-2 → api-3 → api-1`. |
| Postman instalat și utilizabil drept client | Pregătit | Executabil găsit la `/home/valic/.local/bin/postman`; colecție cu 12 cereri și un singur URL de gateway. Importul și executarea în interfața Postman nu au fost verificate. |
| Pornire comună a serviciilor și bazelor | Îndeplinită în Docker | `docker compose up -d --build` a reușit; inițializarea celor 3 replica sets s-a încheiat cu succes. Scriptul `start.sh` există, dar are limita descrisă la F6. |
| Script de populare | Îndeplinită | `seed.sh` a introdus 8 documente prin JSON și 4 prin XML; raportul a returnat 12 înregistrări și venit total 68320. |
| UI pentru baze, accesibil la demonstrație | Îndeplinită în Docker | Cele trei Mongo Express UI au răspuns HTTP 200 la porturile 8081, 8082, 8083, fără solicitare de autentificare în verificarea HTTP. |
| Cache la gateway cu expirare | Îndeplinită ca mecanism; cu defecte de corectitudine | Redis: MISS → HIT, TTL observat 29 s, apoi MISS după 31 s. Invalidarea după scriere a fost verificată cu citirea completă a răspunsului. Vezi F1 și F3. |
| Gateway gata făcut, cu integrare service discovery | Îndeplinită | Ocelot + provider Consul + builder pentru adresa serviciului. |

### Bonusuri

| Bonus | Verdict | Dovezi și limite |
|---|---|---|
| Docker și Kubernetes | Docker verificat; Kubernetes neverificat în execuție | Imaginile Docker se construiesc și serviciile pornesc. `kubectl kustomize k8s/` reușește; nu există context Kubernetes configurat. Vezi F5. |
| Citire și modificare JSON și XML | Îndeplinit pe cererile uzuale | POST, GET, PUT și DELETE verificate în ambele formate; cache-ul greșește pentru anumite valori `Accept` — F3. |
| Prioritate configurabilă | Îndeplinită | Header `X-Priority`, alternativ parametrul `priority`; HIGH a fost procesat înaintea NORMAL/LOW aflate în coadă. `lock` protejează coada comună. |
| Circuit breaker, cu redirecționare către alt nod | Parțial | Timeout, deschidere și fail-fast funcționează. Nu există retry/failover al aceleiași cereri către alt API, iar circuitul este comun rutei — F2. |
| Încă două replici și alegerea unui master | Îndeplinită în scenariul testat | Fiecare shard are 1 PRIMARY + 2 SECONDARY. La oprirea PRIMARY din rs0, `mongo-s0-2` a devenit PRIMARY; citirea globală a returnat ulterior 200 și toate cele 12 documente. Nu s-a demonstrat absența oricărei întreruperi în timpul alegerii. |

Sharding-ul distribuie documente diferite între baze. Replicarea păstrează copii ale aceleiași baze în interiorul fiecărui replica set. Codul le implementează separat; nu sincronizează toate documentele între cele trei shard-uri, ceea ce este coerent cu partiționarea cerută.

## 2. Conformitatea cu indicațiile metodice PDF

| Cerință | Verdict | Observație |
|---|---|---|
| Comunicare prin HTTP | Îndeplinită | Client–gateway și comunicarea între API-uri folosesc HTTP. |
| Procesare concurentă | Îndeplinită funcțional | Controlere asincrone; scatter-gather cu `Task.WhenAll`; gateway-ul permite implicit 2 cereri simultane și gestionează restul în coadă. |
| Model multi-threading thread-per-request, p. 2 | Neîndeplinit literal | Nu există un thread dedicat pe întreaga durată a fiecărei cereri. Se folosește modelul asincron ASP.NET Core. Vezi F4. |
| Colecții thread-safe sau excludere mutuală, p. 2 | Acoperită la nivelul codului inspectat | Coada comună are `lock`; pipeline-urile folosesc `ConcurrentDictionary`; datele sunt gestionate de MongoDB. Nu este o demonstrație formală că toate secvențele concurente de operații sunt tranzacționale. |
| Mapare HTTP în Controller, p. 2 | Îndeplinită | `SalesController` folosește atributele HTTP pentru CRUD. |
| Clientul alege XML/JSON, p. 3 | Îndeplinită pentru cereri uzuale; defect la cache | Formatters ASP.NET Core și headere `Accept`/`Content-Type`; F3 afectează negocierea prin gateway. |
| Comunicarea clientului prin proxy, p. 3 | Îndeplinită în configurația livrată | Clientul accesează portul 8000, fără adresele API-urilor. |
| Smart-proxy pentru păstrarea conexiunilor, p. 3 | Îndeplinit funcțional pentru conexiunea HTTP testată; interpretare extinsă nedemonstrată | Aceeași conexiune TCP client–gateway a servit trei cereri către API-uri diferite. Nu există însă o implementare explicită de registru persistent al conexiunilor sau de Return Address / correlation din pattern-ul indicat de PDF. |
| Caching și load balancing, p. 3 | Implementate și demonstrate | Redis + Round-Robin; corectitudinea cache-ului are problemele F1/F3. |
| PUT pentru transmiterea datelor nodurilor de stocare către DW, p. 1 | Parțial față de descrierea literală | PUT actualizează numai un document existent și returnează 404 pentru unul absent. Nu există un flux distinct sursă → DW pentru încărcarea inițială prin PUT. |
| POST + interogări repetate pentru modificări / PUSH, p. 1 | Nu este implementat un flux distinct de sincronizare cu sursa | PDF-ul formulează POST în acest rol drept posibilitate și PUSH explicit opțional. Nu le-am tratat ca lipsuri obligatorii de aceeași greutate ca HTTP, concurența sau proxy-ul. |
| Cassandra și Redis pentru stocarea conexiunilor | Recomandări | Cassandra nu este obligatorie în PDF; TXT permite orice NoSQL. Redis este folosit pentru cache, nu pentru evidența conexiunilor. Absența Cassandra nu constituie neconformitate. |

Concurența asincronă este o alegere normală în ASP.NET Core, dar nu este echivalentă literal cu thread-per-request. [Documentația Microsoft](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/best-practices?view=aspnetcore-8.0) explică folosirea unui pool de thread-uri pentru numeroase cereri concurente. Este necesară acceptarea acestei echivalențe de către evaluator dacă se aplică strict PDF-ul.

Pattern-ul [Smart Proxy indicat în bibliografia metodică](https://www.enterpriseintegrationpatterns.com/patterns/messaging/SmartProxy.html) păstrează adresa de răspuns și corelează răspunsurile cu solicitantul. Nu am echivalat automat lipsa unui registru Redis cu eșecul cerinței HTTP: conexiunea clientului a fost păstrată efectiv, iar sensul mai larg al cerinței rămâne de justificat la prezentare.

## 3. Probleme concrete și remedieri recomandate

### F1 — Un client poate activa rutarea internă și poate introduce rezultate incomplete în cache

**Impact ridicat asupra corectitudinii datelor și transparenței distribuirii.**

Locuri relevante: [SalesController.cs:151](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Node/Controllers/SalesController.cs:151), [SalesController.cs:188](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Node/Controllers/SalesController.cs:188), [RedisCacheMiddleware.cs:129](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Gateway/RedisCacheMiddleware.cs:129).

Reproducere pe datele seed:

1. GET `/api/sales?check=internal-hop`, `Accept: application/json`, `X-Internal-Shard-Hop: true` → 200, MISS, numai **3** documente din shard-ul local.
2. Același GET, fără headerul intern → 200, HIT, aceleași **3** documente, în loc de **12**.

Gateway-ul transmite headerul venit de la client. Controller-ul îl consideră de încredere și omite agregarea; răspunsul nu are `X-Degraded-Shards`, astfel că intră în cache-ul public. Același mecanism permite și ocolirea verificării proprietarului la scriere.

Remediere: eliminarea headerelor interne la intrarea publică în gateway și acceptarea lor numai pe un canal intern de încredere; verificarea proprietarului înainte de scriere; teste prin gateway pentru aceste scenarii.

### F2 — Circuit breaker comun rutei, fără failover către alt API

Locuri relevante: [GatewayResiliencePipelineProvider.cs:26](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Gateway/GatewayResiliencePipelineProvider.cs:26), [ocelot.json:4](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Gateway/ocelot.json:4).

Cheia circuitului este `ServiceName + UpstreamPathTemplate`, fără identitatea nodului. Toate endpoint-urile CRUD folosesc aceeași rută `/api/{everything}`. Pipeline-ul conține circuit breaker și timeout, fără retry pe un nod alternativ.

După restartul gateway-ului, pentru a porni cu statistici curate:

- Două cereri cu întârziere simulată au returnat 503 după aproximativ 2,5 s și 2,1 s.
- A treia a returnat 503 în aproximativ 7 ms.
- O cerere normală, fără simulare, a returnat tot 503 în aproximativ 5 ms, deși API-urile erau sănătoase.

Prin urmare, timeout/fail-fast există, însă cerința TXT „transmite conexiunea la altul” nu este îndeplinită. Eliminarea din rotație prin health check este un mecanism diferit. De asemenea, `FailureRatio = 0.5` pe 30 s înseamnă că deschiderea după exact două erori depinde de istoricul recent de succese; README simplifică acest comportament.

Remediere: circuite separate pe instanță și selecție a unui alt nod sănătos pentru operațiile la care reîncercarea este sigură; corectarea descrierii din [arhitectura.md:166](/home/valic/UTM/PAD/LAB3_PAD/docs/arhitectura.md:166), care afirmă izolare pe nod și redirecționare.

### F3 — Cache-ul nu respectă negocierea completă a formatului Accept

Loc relevant: [RedisCacheMiddleware.cs:129](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Gateway/RedisCacheMiddleware.cs:129).

Formatul cheii este ales prin simpla prezență a textului `xml`, fără prioritățile `q`.

Reproducere:

1. GET `/api/sales?check=accept`, `Accept: application/json, application/xml;q=0` → serverul produce JSON, dar răspunsul este salvat în cheia `fmt=xml`.
2. Același GET, `Accept: application/xml` → HIT cu **application/json**.

Remediere: negociere corectă a tipului media și o cheie de cache care distinge variantele `Accept`; teste cu preferințe și formate excluse, nu numai `application/json` și `application/xml` izolate.

### F4 — Diferență față de thread-per-request și de rolul PUT din PDF

[Program.cs:29](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Node/Program.cs:29) configurează ASP.NET Core, iar acțiunile sunt asincrone. Acest lucru satisface concurența funcțională, însă nu dovedește modelul de threading cerut explicit pe p. 2.

[SalesController.cs:119](/home/valic/UTM/PAD/LAB3_PAD/src/Warehouse.Node/Controllers/SalesController.cs:119) respinge PUT pentru un ID inexistent. Asta este coerent cu actualizarea CRUD descrisă în README, dar nu acoperă direct încărcarea inițială sursă → DW prin PUT descrisă pe p. 1.

Remediere: documentarea și acceptarea modelului asincron de către evaluator; dacă se cere fluxul literal din PDF, definirea explicită a operației PUT de ingestie/upsert și demonstrarea unui nod sursă. Nu recomand introducerea artificială a `Task.Run` ca pretinsă dovadă de thread-per-request.

### F5 — Kubernetes: configurație furnizată, execuție nedemonstrată și date fără PVC

[02-mongo-shards.yaml:13](/home/valic/UTM/PAD/LAB3_PAD/k8s/02-mongo-shards.yaml:13) definește StatefulSets cu câte 3 replici, dar fără `volumeClaimTemplates` și fără montare de stocare persistentă pentru datele MongoDB. Înlocuirea unui pod nu păstrează prin aceste manifeste propriul său director de date; dacă sunt înlocuiți toți membrii, replicarea singură nu asigură păstrarea bazei.

Validarea `kubectl kustomize` a reușit, dar aceasta nu verifică pornirea, încărcarea imaginilor locale, serviciile sau failover-ul într-un cluster. Nu există context Kubernetes activ pe acest sistem.

În [README.md:98](/home/valic/UTM/PAD/LAB3_PAD/README.md:98), comanda de aplicare ar trebui să folosească `kubectl apply -k k8s/`; `-f k8s/` încearcă să trimită și fișierul Kustomization ca resursă obișnuită.

Remediere: PVC pentru MongoDB și demonstrație reală pe kind/minikube ori alt cluster, cu documentarea modului în care imaginile sunt încărcate.

### F6 — Scripturile pot raporta succes fără să confirme complet disponibilitatea

[start.sh:15](/home/valic/UTM/PAD/LAB3_PAD/scripts/start.sh:15) verifică maximum 40 de iterații, dar afișează „Clusterul este activ” și dacă nu a găsit trei servicii sănătoase. Așteptarea inițială a gateway-ului nu are termen limită. [seed.sh:11](/home/valic/UTM/PAD/LAB3_PAD/scripts/seed.sh:11) nu folosește `curl --fail` și nu verifică explicit 201, deci un răspuns HTTP de eroare poate fi prezentat ca înregistrare trimisă.

Remediere: termene limită, ieșire cu cod nenul când nu se îndeplinesc condițiile și verificarea codului HTTP pentru fiecare operație seed.

## 4. Alte limite relevante

- Când `api-2` este oprit, gateway-ul continuă să funcționeze, dar lista globală conține **8**, nu 12 documente, și include `X-Degraded-Shards: 1`. Datele acelui shard nu sunt accesibile prin celelalte API-uri, chiar dacă replicile MongoDB ale lui există. Comportamentul este semnalizat; nu trebuie prezentat drept acces neîntrerupt la toate datele în cazul căderii unui API.
- Numărul shard-urilor este configurat static. Schimbarea `SHARD_COUNT` schimbă rezultatul `hash % N`, fără o procedură de migrare/rebalansare a datelor. Demonstrația cu trei API-uri este validă; scalarea elastică la un număr arbitrar nu este implementată.
- Consul este înregistrat de API numai la startup și este configurat să elimine serviciul după o perioadă de stare critică. Codul nu conține reînregistrare periodică după o eventuală eliminare în timp ce procesul API rămâne pornit. Acesta este un risc constatat static, fără un test de indisponibilitate prelungită în acest audit.
- POST folosește upsert: un ID deja existent este suprascris și răspunsul rămâne 201. CRUD există, însă semantica duplicatelor merită documentată ori schimbată în 409.

## 5. Validări efectuate și limitele lor

- `docker compose config --quiet`: succes.
- `docker compose up -d --build`: succes; Dockerfiles pentru .NET 8 se construiesc, iar aplicațiile rulează în containere.
- `seed.sh`: succes, 12 înregistrări, total 68320, distribuție pe shard-uri 3/4/5.
- CRUD efectiv prin gateway în JSON și XML; documentele temporare de audit au fost șterse prin API.
- GET de listă și raport, Round-Robin, MISS/HIT, expirare după 31 s și invalidare după scriere.
- UI-urile Mongo Express: HTTP 200 pe toate cele 3 porturi.
- Prioritate: scriptul demonstrativ a procesat cererile HIGH înaintea celor NORMAL/LOW aflate în așteptare.
- Failover MongoDB: nou PRIMARY și 12 documente accesibile după oprirea PRIMARY inițial din rs0; membrul oprit a fost repornit.
- Health check API: API oprit exclus de Consul, trafic distribuit între ceilalți; API repornit ulterior.
- Reproduceri pentru F1, F2 și F3.
- HTTP keep-alive: trei cereri pe același port TCP al clientului, servite succesiv de trei API-uri diferite.
- `kubectl kustomize k8s/`: succes. `kubectl config current-context`: niciun context configurat; deploy Kubernetes neefectuat.
- **Suita xUnit nu a fost executată cu succes.** `dotnet test Warehouse.sln` a rămas în etapa de restore; încercarea offline a identificat reference packs cerute de SDK care lipsesc din cache: ASP.NET Core Ref 8.0.33 și reference packs 10.0.14. Cache-ul repository-ului conține versiuni 8.0.32 / 10.0.13. Încercările cu suprascrieri temporare în `/tmp` nu au rezolvat întregul restore. Nu atribui acest blocaj unui test care ar fi eșuat și nu îl consider dovadă că aplicația nu se compilează: build-ul Docker .NET 8 a reușit.
- Testele existente înlocuiesc MongoDB și clientul peer cu implementări în memorie/stub în testele API. Chiar dacă ar trece, ele nu ar demonstra singure funcționarea întregului cluster.

La finalul auditului, containerele de verificare au fost oprite pentru a nu lăsa cele 9 procese MongoDB și restul serviciilor active. Nu au fost șterse imagini sau volume și nu a fost modificat codul aplicației. Singurul fișier adăugat în repository de acest audit este prezentul raport.

## 6. Ordinea recomandată înainte de prezentare

1. Corectarea F1: protejarea headerului intern și a rutării pe shard.
2. Corectarea F3: negocierea formatului în cache.
3. Completarea F2: izolare pe nod și failover, dacă se revendică bonusul integral.
4. Justificarea modelului de concurență și a operațiilor sursă–DW în raport cu PDF-ul.
5. Demonstrarea Kubernetes pe cluster și adăugarea persistenței.
6. Verificări de readiness și coduri HTTP în scripturi; rularea suitei de teste într-un mediu cu reference packs disponibile.
