# Remedieri și verificări — 5 noiembrie 2026

Acest document descrie starea după corecțiile solicitate. `raport-conformitate.md` păstrează auditul inițial ca istoric; constatările sale nu trebuie interpretate drept descriere a codului actual.

## Probleme corectate

| Constatare inițială | Remediere | Dovadă |
|---|---|---|
| F1: headerul intern putea ascunde shard-uri și contamina cache-ul | Gateway-ul elimină `X-Internal-*`; API-ul refuză accesul intern la un ID care aparține altui shard | Test de integrare prin gateway și test API pentru scriere pe shard greșit |
| F2: circuit comun rutei și lipsa failover-ului | Registry Polly cu circuit separat pe adresă API; citirile eșuate sunt reîncercate pe maximum trei adrese distincte descoperite în Consul | Teste pentru circuit izolat, timeout, anulare și POST nerepetat; test real cu API lent în Docker și Kubernetes |
| F3: variante Accept incompatibile în aceeași cheie de cache | Cheia include hash-ul întregului header Accept; ASP.NET Core negociază reprezentarea | JSON cu `application/xml;q=0` urmat de XML nu mai returnează JSON din cache |
| F4: lipsa modelului thread-per-request | Middleware de laborator cu thread dedicat și context de continuări pentru fiecare cerere de date, cu maximum 128 active pe API | Două cereri concurente au fire distincte și revin pe propriul fir după await; header verificat și prin gateway în Kubernetes |
| F4: PUT nu putea încărca date noi | PUT face upsert: 201 pentru document nou, 200 la înlocuire; seed utilizează PUT | Test API și teste reale JSON/XML prin gateway |
| F5: MongoDB în Kubernetes fără persistență | PVC de 1 GiB pentru fiecare membru și montare în `/data/db`; readiness probes | Nouă PVC-uri Bound; înlocuirea unui pod a păstrat markerul din volum și toate cele 12 documente |
| F5: Kubernetes neverificat în execuție | Deploy efectiv într-un cluster kind izolat, cu kubeconfig separat | Job inițializare Completed; toate API-urile, gateway-ul, infrastructura și nouă membri MongoDB Ready |
| F6: scriptul de pornire putea raporta succes fără API-uri sănătoase | Termene limită și verificare explicită a celor trei înregistrări sănătoase | Test de proces cu Consul gol; scriptul termină cu eroare |
| F6: seed putea ignora eșecuri HTTP | Timeout curl, tratarea erorilor și acceptarea explicită numai a statusurilor 200/201 | Server HTTP de test cu 500: seed termină imediat cu eroare |

Au fost corectate și probleme conexe, observate în audit sau demonstrate prin teste:

- **GET concurent cu scriere:** o citire veche putea repopula cache-ul după invalidare. Generația din Redis este acum inclusă în cheie și incrementată înainte de returnarea corpului răspunsului unei scrieri reușite. Testul reproduce cursa și verifică faptul că următoarea citire obține datele noi.
- **POST duplicat:** folosește inserare atomică și returnează 409, păstrând documentul existent. PUT rămâne operația de înlocuire/ingestie.
- **Înregistrare Consul pierdută:** un BackgroundService verifică periodic existența înregistrării și o recreează. Am eliminat efectiv înregistrarea unui API sănătos; a reapărut fără restartul API-ului.
- **Replici API în Kubernetes:** ID-ul Consul este numele podului, iar adresa este IP-ul podului. Scalarea deployment-ului `api-1` la două replici a produs patru înregistrări API distincte, două pentru shard 0, fără duplicarea documentelor din agregare. Replica suplimentară a fost apoi retrasă.
- **Importul imaginilor în kind cu Docker 29:** exportul implicit putea referi manifeste de platformă absente. `scripts/load-kind-images.sh` exportă explicit o platformă și încarcă arhiva completă. Metoda a fost utilizată cu succes pe acest sistem. Context: [problema raportată în proiectul kind](https://github.com/kubernetes-sigs/kind/issues/4224).
- **Testele blocate în audit:** reference packs lipsă au fost recuperate din NuGet oficial. `NuGet.Config` folosește cache-ul local `.nuget/`. Nu sunt folosite suprascrierile experimentale ale versiunilor din `/tmp` pentru verificarea finală.
- **Documentație și Postman:** au fost actualizate semantica POST/PUT, demonstrația failover-ului, limitele reale ale replicării și comenzile Kubernetes cu `apply -k`.

## Validarea finală

| Verificare | Rezultat |
|---|---|
| `dotnet test Warehouse.sln --no-restore` | 23 teste trecute, 0 eșuate, 0 omise |
| `python3 -m unittest discover -s tests -p 'test_*.py' -v` | 2 teste trecute pentru comportamentul scripturilor la erori |
| `python3 scripts/verify-integration.py` în Docker Compose | 6 teste trecute |
| Aceeași suită de integrare, prin gateway în Kubernetes | 6 teste trecute |
| Build Docker pentru API și gateway | Succes, .NET 8 |
| `docker compose config --quiet` | Succes |
| `bash -n scripts/*.sh` | Succes |
| `git diff --check` | Succes |
| `kubectl kustomize k8s/` | Succes |
| `kubectl apply --dry-run=server -k k8s/` | Succes pe clusterul de verificare |
| Pornire efectivă Kubernetes și inițializare replica sets | Succes |
| Înlocuire pod MongoDB și verificare PVC | Marker păstrat pe noul UID de pod; 12 documente accesibile, fără `X-Degraded-Shards` |
| Scalare API în același shard | Patru identități independente, 12 documente în agregare |
| HTTP keep-alive prin gateway | Aceeași conexiune client, trei cereri servite de trei API-uri diferite |

Cele șase teste de integrare verifică utilizarea efectivă a cache-ului Redis cu TTL, filtrarea headerului fals, variantele Accept, ingestia PUT și invalidarea, CRUD JSON/XML cu POST duplicat și failover-ul citirilor când un API este lent. Documentele temporare sunt șterse prin API.

Regresiile principale au fost reproduse înainte de modificarea implementării: testele API și cache au eșuat pe comportamentul vechi, iar cele cinci scenarii inițiale de integrare au eșuat pe imaginile vechi. Testele pentru cursa GET/scriere și POST duplicat au fost observate eșuând înaintea remedierii. Nu sunt prezentate drept dovadă doar teste construite din aceleași formule ca implementarea.

## Mediul verificării Kubernetes

- kind v0.33.0, Kubernetes v1.37.0; imaginile aplicațiilor folosesc .NET 8.
- Cluster local: `pad-lab3-check`, fără modificarea contextului Kubernetes implicit al utilizatorului.
- Kubeconfig: `/tmp/pad-lab3-check.kubeconfig`.
- Nouă PVC-uri, fiecare de 1 GiB, StorageClass `standard`.
- Accesul pentru verificări s-a făcut prin port-forward local 18000 către serviciul gateway.
- La final au fost oprite port-forward-ul, clusterul de verificare și serviciile Docker Compose. Imaginile, volumele și clusterul nu au fost șterse.

Pentru reluarea clusterului temporar existent, cât timp fișierul kubeconfig este disponibil:

```bash
docker start pad-lab3-check-control-plane
KUBECONFIG=/tmp/pad-lab3-check.kubeconfig kubectl -n pad-lab3 get pods,pvc
KUBECONFIG=/tmp/pad-lab3-check.kubeconfig kubectl -n pad-lab3 port-forward service/gateway 18000:8080
```

Pentru o demonstrație nouă în Docker, pornește din repository `./scripts/start.sh`, apoi `./scripts/seed.sh` și `python3 scripts/verify-integration.py`.

## Limite care rămân explicite

- Failover-ul automat al unei cereri cu rezultat incert este aplicat citirilor. Scrierile nu sunt repetate automat după timeout; se evită dublarea efectelor unei operații deja executate de server.
- Numărul de shard-uri pentru date existente este static. Adăugarea unor replici API pentru un shard este suportată; schimbarea `SHARD_COUNT` necesită o migrare separată a datelor.
- Replica sets și PVC-urile nu reprezintă backup în afara clusterului. Alegerea unui nou PRIMARY poate provoca o întrerupere temporară.
- Un shard fără niciun API disponibil poate lipsi din agregări; răspunsul este semnalizat prin `X-Degraded-Shards` și nu este memorat în cache.
- Smart-proxy este demonstrat în sens HTTP: conexiune client păstrată și răspunsuri corelate de gateway. Pattern-ul de broker de mesaje cu Return Address și un registru Redis al conexiunilor nu fac parte din această arhitectură; recomandarea Redis din PDF pentru stocarea conexiunilor nu trebuie confundată cu folosirea lui pentru cache.
- Nu a fost introdus un nod sursă independent cu polling pentru modificări: ingestia prin PUT este demonstrată de seed, iar fluxurile POST/pull și PUSH prezentate ca posibilitate/opțiune în PDF rămân în afara implementării.
