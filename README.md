# PAD — Data Warehouse distribuit

REST API în C# / .NET 8, cu trei shard-uri MongoDB independente, fiecare replicat pe trei membri. Clientul folosește un singur Ocelot Gateway, care descoperă API-urile prin Consul și distribuie cererile Round-Robin. Redis păstrează temporar răspunsurile, iar Polly izolează erorile pe fiecare API.

## Pornire în Docker

Necesare: Docker cu Compose, Bash, curl, Python 3 și `timeout` din coreutils.

```bash
./scripts/start.sh
./scripts/seed.sh
python3 scripts/verify-integration.py
```

`start.sh` verifică disponibilitatea gateway-ului și a celor trei API-uri în Consul. La timeout sau eroare termină cu un cod nenul. Termenul de așteptare poate fi configurat prin `STARTUP_TIMEOUT_SECONDS` (implicit 240).

`seed.sh` încarcă 12 documente prin PUT, 8 în JSON și 4 în XML. Poate fi repetat fără a crea duplicate. Eșecurile HTTP opresc scriptul. URL alternativ: `GATEWAY_URL=http://localhost:8000`.

| Interfață | Adresă |
|---|---|
| Gateway | http://localhost:8000 |
| Consul UI | http://localhost:8500 |
| Mongo Express shard 0 / 1 / 2 | http://localhost:8081 / http://localhost:8082 / http://localhost:8083 |

API-urile nu au porturi publicate în Compose. Interfețele de laborator rămân deschise, fără autentificare. Colecția pentru Postman este `postman/PAD_Lab3.postman_collection.json` și folosește exclusiv gateway-ul.

## Contract REST

| Metodă | Path | Comportament |
|---|---|---|
| GET | `/api/sales` | Datele din toate shard-urile disponibile; filtre `region`, `category` |
| GET | `/api/sales/{id}` | Document, sau 404 |
| POST | `/api/sales` | Creează un document: 201; ID duplicat: 409 |
| PUT | `/api/sales/{id}` | Ingestie/înlocuire idempotentă: 201 dacă este nou, 200 dacă exista |
| DELETE | `/api/sales/{id}` | Ștergere: 204; absent: 404 |
| GET | `/api/sales/reports` | Agregări pe regiuni și categorii |

Pentru JSON folosește `Accept: application/json` și, la scriere, `Content-Type: application/json`. Pentru XML folosește `application/xml`. În XML rădăcina unui document este `<SaleRecord>`, cu proprietăți precum `<Id>`, `<Quantity>`, `<UnitPrice>`. Negocierea este făcută de ASP.NET Core, iar cache-ul diferențiază întregul header Accept, inclusiv ponderile `q`.

PUT permite unui nod sursă să trimită date noi spre DW, conform fluxului din indicațiile metodice. Scriptul seed demonstrează acest flux. POST este destinat creării unei entități noi și nu suprascrie datele existente.

## Distribuirea și protejarea datelor

Hash-ul determinist FNV-1a al ID-ului selectează proprietarul documentului: `hash(id) % SHARD_COUNT`. Un API care primește o cerere pentru alt shard o redirecționează către un peer sănătos descoperit în Consul. Listele și rapoartele combină datele din toate shard-urile.

Gateway-ul elimină toate headerele `X-Internal-*` trimise de clienți. API-urile refuză o cerere internă de acces la un document dacă au fost contactate pe shard-ul greșit. API-urile și traficul peer trebuie să rămână în rețeaua internă.

Sharding-ul este implementat în aplicație, peste trei replica sets MongoDB distincte. Nu există `mongos` sau rebalansare automată la modificarea numărului de shard-uri. Pentru date existente, `SHARD_COUNT` se păstrează constant. Kubernetes permite replicarea API-urilor aceluiași shard, cu identități Consul distincte pentru fiecare pod.

## Demonstrarea funcțiilor

- **Round-Robin:** repetă GET cu `Cache-Control: no-cache`; `X-Served-By` arată API-ul ales.
- **Cache:** repetă aceeași cerere GET fără `no-cache`: `X-Cache: MISS`, apoi `HIT`, cu `X-Cache-TTL`. Expirarea implicită este 30 s (`CACHE_TTL_SECONDS`). Redis indisponibil și răspunsurile parțiale duc la BYPASS. O scriere reușită schimbă generația cache-ului înainte de returnarea corpului răspunsului; un GET început anterior nu poate reactiva datele vechi.
- **Prioritate:** `X-Priority: high | normal | low`, alternativ `?priority=high`; `./scripts/demo-priority.sh` demonstrează ordinea cererilor aflate în coadă. Limita simultană este `GATEWAY_MAX_CONCURRENT`, implicit 2.
- **Circuit breaker / failover:** trimite GET cu `Cache-Control: no-cache`, `X-Simulate-Fail-Node: api-1`, `X-Simulate-Delay-Ms: 4000`. Cererea care ajunge la API-ul lent expiră după aproximativ 2,5 s și este reîncercată pe un alt API sănătos. `X-Failover-From` și `X-Failover-Attempts` arată redirecționarea. Circuitul este separat pentru fiecare adresă API; la minimum două rezultate și cel puțin 50% eșecuri în fereastra de 30 s, se deschide pentru 10 s. Nu înseamnă garantat două eșecuri consecutive indiferent de istoricul recent.
- **Scrieri cu rezultat incert:** POST/PUT/DELETE nu se repetă automat după timeout sau eroare de transport. Clientul poate verifica rezultatul; PUT poate fi retrimis idempotent.
- **Service discovery:** `docker stop pad-api-2`, apoi verifică Consul și cererile fără cache. `docker start pad-api-2` îl restabilește. API-urile verifică periodic înregistrarea și se reînregistrează dacă Consul le elimină sau repornește.
- **Replicare MongoDB:** fiecare shard are 1 PRIMARY și 2 SECONDARY. `docker stop pad-mongo-s0-1` permite alegerea altui PRIMARY; verifică `rs.status()` pe `pad-mongo-s0-2`, apoi repornește membrul oprit. Alegerea poate provoca erori temporare; nu este promisă o tranziție fără nicio întrerupere.

Dacă API-ul unic al unui shard cade, celelalte API-uri pot răspunde cu date parțiale și header `X-Degraded-Shards`. Replicarea MongoDB protejează baza, dar nu înlocuiește procesul API. Pentru disponibilitatea completă a shard-ului, rulează mai multe replici API pentru acesta în Kubernetes.

## Modelul de concurență din metodică

Nodurile folosesc implicit `REQUEST_EXECUTION_MODE=thread-per-request`: fiecare cerere de date primește un thread dedicat, care execută și continuările asincrone capturate de contextul cererii. Sunt maximum 128 de cereri active de acest tip pe API; celelalte așteaptă un loc. Headerul `X-Request-Thread` identifică firul de execuție. Health checks nu alocă un thread dedicat.

`REQUEST_EXECUTION_MODE=async` selectează modelul ASP.NET Core obișnuit, mai potrivit pentru încărcări mari. Controller-ele și operațiile MongoDB rămân asincrone în ambele moduri. Cozile și starea partajată folosesc mecanisme de sincronizare.

Conexiunea HTTP client–gateway poate fi păstrată între cereri către API-uri diferite. Acesta este comportamentul Smart-proxy HTTP demonstrat; proiectul nu implementează un broker de mesaje cu Return Address sau un registru Redis al conexiunilor.

## Kubernetes

Manifestele au StatefulSets cu câte 3 membri MongoDB, volume persistente de 1 GiB pentru fiecare membru, Job de inițializare, readiness probes, Consul, Redis, API-uri și gateway. Clusterul trebuie să ofere o clasă implicită de stocare dinamică sau PVC-urile trebuie adaptate clasei disponibile.

Pentru kind este necesar CLI-ul `kind`. Scriptul de încărcare exportă explicit o singură platformă, evitând importul unor indexuri multi-platformă incomplete în Docker 29. Implicit folosește `linux/amd64`; pe ARM setează `IMAGE_PLATFORM=linux/arm64` și construiește imaginile pentru acea platformă.

```bash
docker build -t warehouse-node:latest -f src/Warehouse.Node/Dockerfile .
docker build -t warehouse-gateway:latest -f src/Warehouse.Gateway/Dockerfile .
# Pentru kind, după crearea clusterului:
./scripts/load-kind-images.sh pad-lab3
# Selectează clusterul potrivit prin KUBECONFIG/context înainte de deploy:
./scripts/deploy-k8s.sh
kubectl -n pad-lab3 port-forward service/gateway 18000:8080
```

În alt terminal:

```bash
GATEWAY_URL=http://localhost:18000 ./scripts/seed.sh
FAIL_NODE_ID=$(kubectl -n pad-lab3 get pods -l app=api-1 -o jsonpath='{.items[0].metadata.name}') \
GATEWAY_URL=http://localhost:18000 python3 scripts/verify-integration.py
```

`kubectl apply -k k8s/` aplică resursele. `kubectl kustomize k8s/` verifică doar generarea manifestelor. PVC-urile păstrează datele la înlocuirea podurilor; ștergerea volumelor sau a clusterului poate elimina datele.

## Teste

Suita xUnit necesită .NET SDK 10; aplicațiile și imaginile rămân pe .NET 8. `NuGet.Config` folosește cache-ul local ignorat `.nuget/`.

```bash
dotnet restore Warehouse.sln
dotnet test Warehouse.sln --no-restore
python3 -m unittest discover -s tests -p 'test_*.py' -v
# Cu stack-ul pornit și populat:
python3 scripts/verify-integration.py
```

Testele de integrare exercită gateway-ul, Redis, Consul și MongoDB reale. Creează documente temporare pe care le șterg în final și simulează întârzierea unui API. În Kubernetes setează `FAIL_NODE_ID` la numele unui pod API. Rezultatele și limitele verificărilor sunt consemnate în `docs/remedieri-verificare.md`; auditul inițial este în `docs/raport-conformitate.md`.
