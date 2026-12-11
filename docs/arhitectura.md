# Arhitectură și contracte de funcționare

## Traseul unei cereri

```text
Postman / client HTTP
  → Ocelot Gateway
      → eliminare headere interne provenite de la client
      → coadă cu prioritate
      → cache Redis, variantă Accept și generație
      → selecție inițială Round-Robin din Consul
      → circuit Polly separat pentru fiecare adresă API
      → API / Controller
          → repository MongoDB local, dacă este proprietarul ID-ului
          → peer descoperit în Consul, dacă ID-ul aparține altui shard
          → scatter-gather pentru liste și rapoarte
```

## Gateway

`PublicRequestMiddleware` elimină `X-Internal-*` înainte de cache și Ocelot. Nodurile API nu sunt expuse prin porturi publice în Compose, iar în Kubernetes sunt servicii interne. O cerere internă ajunsă la un shard neproprietar este respinsă cu 409 și nu scrie în baza locală.

`RedisCacheMiddleware` diferențiază path-ul, query-ul și întregul header Accept. Framework-ul API decide reprezentarea JSON/XML; middleware-ul nu încearcă să ghicească negocierea din prezența cuvântului `xml`.

Redis stochează generația curentă într-o cheie. După o scriere reușită, generația este incrementată înainte ca răspunsul să fie trimis clientului. Răspunsurile GET începute în generația precedentă rămân inaccesibile cererilor noi, chiar dacă sunt salvate ulterior. Cheile de răspuns expiră prin TTL, fără un index cu intrări expirate. Răspunsurile parțiale nu sunt memorate.

`NodeFailoverHandler` este un DelegatingHandler global în Ocelot. Nodul inițial este ales de Ocelot; la un GET/HEAD eșuat, handler-ul selectează altă adresă sănătoasă din Consul, cu maximum trei încercări pe adrese distincte. Copiază metoda, path-ul, query-ul, headerele și conținutul cererii în mesaje HTTP noi. Răspunsurile eșuate abandonate sunt eliberate.

`NodeCircuitRegistry` partajează un circuit pentru fiecare autoritate downstream, independent de rutele sau instanțele de handler. Polly tratează excepțiile de conexiune, timeout-ul și statusurile 5xx drept eșecuri; nu tratează anularea clientului drept o cerere de failover. Setările sunt: timeout 2500 ms pe încercare, fereastră 30 s, prag 50% la minimum 2 rezultate, deschidere 10000 ms. Succesul pe alt API nu resetează circuitul nodului defect.

POST, PUT și DELETE nu sunt repetate automat: o eroare de transport poate surveni după aplicarea scrierii. PUT este idempotent și poate fi repetat explicit de client după verificarea rezultatului. Lipsa unui API receptiv produce 503.

## API-uri și stocare

Există trei shard-uri logice, calculate prin FNV-1a UTF-8 al ID-ului modulo numărul de shard-uri. În Compose, fiecare shard are un API și un replica set MongoDB cu trei membri. În Kubernetes, fiecare API folosește numele podului drept ID Consul și IP-ul podului drept adresă; replicarea deployment-ului nu suprascrie înregistrarea altui pod.

POST folosește inserare atomică și răspunde 409 la ID duplicat. PUT face replace/upsert atomic și răspunde 201 la inserare sau 200 la înlocuire, permițând ingestia din noduri sursă. DELETE este atomic pentru documentul respectiv. Secvențele de operații distincte nu sunt tranzacții distribuite.

Listele și rapoartele citesc shard-ul local și celelalte shard-uri în paralel. Dacă un shard nu poate fi citit, răspunsul este 200 cu datele disponibile și `X-Degraded-Shards`; clientul trebuie să țină cont de acest indicator. Replica sets protejează bazele; disponibilitatea API-ului unui shard necesită replicarea acelui API.

## Concurență

Modul implicit de laborator alocă un thread dedicat fiecărei cereri de date. Un SynchronizationContext cu o coadă de continuări permite executarea continuărilor capturate pe același thread, fără a transforma `Task.Run` într-o pretinsă dovadă de thread-per-request. Limita este 128 de cereri active pe API; verificările de sănătate folosesc direct pipeline-ul ASP.NET Core.

Modul `REQUEST_EXECUTION_MODE=async` folosește execuția obișnuită ASP.NET Core. Codul controller-elor este comun și asincron. Coada gateway-ului este protejată cu lock, iar registry-ul circuitelor folosește ConcurrentDictionary și Lazy pentru inițializare unică.

## Descoperire și recuperare

Un BackgroundService verifică la fiecare 5 secunde înregistrarea API-ului în Consul și o recreează dacă lipsește. Nu reînregistrează permanent un serviciu existent, ceea ce ar reseta starea health check-ului. Verificările HTTP au interval 5 s și timeout 3 s. O înregistrare critică poate fi eliminată după cel puțin un minut, apoi recuperată automat.

## Kubernetes și persistență

Fiecare membru MongoDB are un PVC de 1 GiB montat în `/data/db`. Numele de membru DNS este stabil prin StatefulSet și headless Service. Job-ul de inițializare este idempotent și are termen limită. API-urile au readiness probes care depind de ping-ul MongoDB. Gateway-ul și API-urile publică health endpoints, iar scriptul de deploy așteaptă Job-ul și rollout-urile.

Manifestele solicită o clasă implicită de stocare dinamică; la alte clustere trebuie configurat storageClassName. Volumele nu reprezintă backup în afara clusterului. Redis este cache regenerabil, iar API-urile refac descoperirea după pierderea stării Consul.

## Limite explicite

- Numărul shard-urilor este static pentru datele existente; nu există migrare automată la modificarea SHARD_COUNT.
- Un failover MongoDB poate provoca erori temporare în perioada alegerii noului PRIMARY.
- Smart-proxy este demonstrat prin păstrarea conexiunii HTTP către client și corelarea request/response a gateway-ului. Nu există un broker de mesaje cu Return Address sau un registru persistent Redis al conexiunilor.
- Interfețele rămân deschise pentru demonstrația de laborator, conform cerinței. Rețeaua internă separă traficul peer de intrarea publică în gateway.
