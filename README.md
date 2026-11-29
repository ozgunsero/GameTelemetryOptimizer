# Game Telemetry & Background Optimizer

Oyun oynarken Windows tanılama (telemetri) servislerini ve oyunların **anti-cheat dışı** analitik / crash-reporter
bileşenlerini **yalnızca resmi Windows yönetim arayüzleriyle**, **yedekli** ve **tek tıkla geri alınabilir**
şekilde yöneten WPF masaüstü uygulaması (.NET 10 LTS + .NET 11).

## Hedef .NET sürümleri

Sistem taramasına (2026-11-24) ve Microsoft destek politikasına göre seçildi:

| Sürüm | Kurulu runtime | Kanal | Destek sonu | Hedef mi? |
|---|---|---|---|---|
| .NET 8 | 8.0.34 | LTS | 10.11.2026 — **bitti** | Hayır |
| .NET 9 | 9.0.23 | STS | 10.11.2026 — **bitti** | Hayır |
| .NET 10 | 10.0.15 | LTS | 14.11.2028 | **Evet (birincil)** |
| .NET 11 | 11.0.0 | STS | 14.11.2028 | **Evet** (SDK 11 varsa) |

- `net10.0-windows` her zaman, `net11.0-windows` yalnızca .NET 11 SDK'sı kuruluysa derlenir (`Directory.Build.props`).
- Paketler hedefin servis sürümüyle eşleşir (`Directory.Packages.props`: 10.0.15 / 11.0.0); NuGetAudit geçişli bağımlılıkları da denetler.
- Uygulama `RollForward=Major` ile yayınlanır: .NET 10 kaldırılırsa .NET 11'de çalışır, desteği bitmiş sürümlere asla inmez.
- Açılışta çalışılan runtime ve destek bitiş tarihi günlüğe ve durum çubuğuna yazılır; destek bitmişse veya 90 günden az kaldıysa uyarı gösterilir.
- C# 14, `System.Threading.Lock` (.NET 9+) ve `latest-recommended` kod analizi kullanılır (0 uyarı).

## Kesin güvenlik sınırları

| Yapılmaz | Bunun yerine |
|---|---|
| Oyun belleğine erişim, DLL injection, hook, `.exe/.dll` yamalama | Yalnızca `Process` API (kapatma, öncelik, affinity). Exe yolu bile `PROCESS_QUERY_LIMITED_INFORMATION` ile okunur; `Process.MainModule` (bellek okur) kullanılmaz. |
| Anti-cheat süreç/servis/sürücü/dosya/alan adına dokunma | `AntiCheatGuard` her işlemden önce sorgulanır (EAC, BattlEye, Vanguard, FACEIT, EA AC, PunkBuster, nProtect, XIGNCODE, ACE…). Kullanıcı listeye eklese bile reddedilir. |
| İkili dosya düzenleme | Yalnızca `.ini`, `.cfg`, `.json`; symlink/junction, Windows klasörü ve >4 MB dosyalar reddedilir. |
| Kabuk/PATH üzerinden komut çalıştırma | `sc`, `schtasks`, `netsh`, `powercfg`, `logman`, `ipconfig` yalnızca `System32` tam yolundan, `ArgumentList` ile (enjeksiyon yok, beyaz liste). |
| Oyunu yönetici olarak başlatma | "Oyunu Başlat" ve arka plan uygulamalarının yeniden açılması `explorer.exe` üzerinden **normal kullanıcı** bağlamında yapılır. |

## Mimari (Clean Architecture + MVVM)

```
GameOptimizer.sln
├─ Directory.Build.props            ← hedefler (net10.0 + koşullu net11.0), C# 14, analiz düzeyi
├─ Directory.Packages.props         ← merkezi, hedefe göre paket sürümleri
├─ .editorconfig                    ← bilinçli kapatılan analiz kuralları (gerekçeli)
├─ src/
│  ├─ GameOptimizer.Core/           ← saf domain (bağımlılık yok)
│  │  ├─ Models/                    BackupEntry/Session/State, GameProfile, AppSettings, ConfigRules, Results, Enums
│  │  ├─ Abstractions/Interfaces.cs IStateBackupManager, IStateRestorer, I*Tweaker, IProcessWatcher, ...
│  │  ├─ Catalog/KnownTargets.cs    servisler, CEIP görevleri, önerilen süreç/alan adı/ETW listeleri, varsayılan .ini kuralları
│  │  └─ Security/AntiCheatGuard.cs kesin güvenlik sınırı
│  ├─ GameOptimizer.Application/    ← iş akışı (yalnızca Core'a bağlı)
│  │  ├─ OptimizationEngine.cs      Standart/Gelişmiş katman, çift kapı, Restore işlemleri
│  │  ├─ GameSessionCoordinator.cs  oyun başla → uygula, oyun kapan → (gecikmeli) geri al
│  │  └─ HelperProcessMonitor.cs    oyun süresince crash-reporter politikası
│  ├─ GameOptimizer.Infrastructure/ ← Windows uygulamaları
│  │  ├─ Backup/StateBackupManager.cs        write-ahead yedek, SHA-256 dosya yedeği, LIFO geri alma
│  │  ├─ Persistence/                         AppPaths, atomik JSON yazımı, ayar/profil/kural depoları
│  │  ├─ Platform/                            AdminPrivilegeService, CommandRunner
│  │  ├─ Services/WindowsServiceTweaker.cs    ServiceController + sc.exe
│  │  ├─ Tasks/ScheduledTaskTweaker.cs        schtasks.exe (dil bağımsız /XML)
│  │  ├─ Processes/                           ProcessTweaker, PollingProcessWatcher, ProcessInspector
│  │  ├─ Config/ConfigTelemetryPatcher.cs     .ini/.cfg/.json bayrak yaması (+ satır koruyan düzenleyiciler)
│  │  ├─ Network/                             HostsFileBlocker, FirewallBlocker, NetworkBlocker (acil geri alma)
│  │  ├─ Power/PowerPlanManager.cs            powercfg
│  │  └─ Etw/EtwSessionManager.cs             logman
│  └─ GameOptimizer.App/            ← WPF (kompozisyon kökü)
│     ├─ App.xaml(.cs)              yönetici denetimi, DI, çökme sonrası kurtarma
│     ├─ app.manifest               requireAdministrator
│     ├─ ViewModels/                GameLibraryViewModel, MainViewModel, SettingsViewModel, ProfileViewModel
│     ├─ Views/                     MainWindow (FluentWindow + NavigationView)
│     │  └─ Pages/                  LibraryPage, ProfilesPage, ActivityPage, SettingsPage
│     └─ Services/DialogService.cs
└─ tests/GameOptimizer.Tests/       ← yönetici gerektirmeyen birim testleri (47 test × net10 + net11)
```

## Yedekleme ve geri alma modeli

Tüm durum `%ProgramData%\GameTelemetryOptimizer\` altındadır:

```
backup_state.json   (+ .bak)     oturumlar ve her değişikliğin orijinal durumu
backups/<entryId>/<dosya>         .ini / hosts dosyalarının birebir, salt-okunur, SHA-256 doğrulamalı kopyaları
settings.json, profiles.json
rules/telemetry_rules.json        düzenlenebilir .ini/.cfg/.json kuralları
logs/yyyy-MM-dd.log
```

1. **Write-ahead:** Orijinal durum, değişiklikten *önce* atomik olarak diske yazılır (`Pending` → `Applied`). Uygulama
   çökerse bir sonraki açılışta geri alınmamış oyun oturumları için geri alma önerilir.
2. **Tekil orijinal:** Aynı hedef için geri alınmamış kayıt varsa yeni "orijinal" alınmaz — zaten değiştirilmiş bir
   durum asla orijinal diye yedeklenmez.
3. **LIFO:** Oturumlar ve kayıtlar ters sırada geri alınır; her `IStateRestorer` idempotenttir.
4. **Dosya geri yükleme:** Yedek hash'i doğrulanır; mevcut dosyanın (oyun içi değişiklikler) `pre-restore_*` kopyası alınır;
   öznitelikler ve son yazma zamanı da geri yüklenir.

Oturum türleri: `GameSession` (oyun kapanınca otomatik geri alınır), `Manual` ("Standart Ayarları Şimdi Uygula"),
`PersistentConfig` (kalıcı .ini yaması). **Varsayılanlara Geri Dön** hepsini geri alır.

## Oyun Kütüphanesi ve "Optimize Et ve Başlat"

Uygulama açılışta kurulu oyunları **salt-okunur** olarak tarar (`Infrastructure/Discovery`):

| Kaynak | Okunan veri | Başlatma |
|---|---|---|
| Steam | `libraryfolders.vdf` + `appmanifest_*.acf` (tüm kütüphane diskleri) | `steam://rungameid/<id>` |
| Epic Games | `%ProgramData%\Epic\...\Manifests\*.item` | `com.epicgames.launcher://apps/...` |
| GOG | `HKLM\...\GOG.com\Games` | exe |
| Ubisoft Connect | `HKLM\...\Ubisoft\Launcher\Installs` | `uplay://launch/<id>/0` |
| Elle | "Exe ile Ekle" | exe |

Her kurulum klasörü için ana exe (Unreal `*-Shipping.exe`, Unity `Oyun.exe + Oyun_Data`, aksi halde boyut/isim puanı),
motor, anti-cheat (EAC, BattlEye, Vanguard…), hata raporlayıcılar (`CrashReportClient`, `BsSndRpt`, `crs-uploader`…)
ve Unreal yapılandırma klasörü tespit edilir. Microsoft Store/Xbox oyunları korumalı klasörde olduğu için taranmaz.

**Optimize Et ve Başlat:** profil yoksa güvenli varsayılanlarla oluşturulur (ilk seferde ne yapılacağı gösterilir),
telemetri ayarları aktif moda göre uygulanır, oyun launcher adresiyle **normal kullanıcı** olarak başlatılır.
Oyun kurulum klasöründen izlenir; son süreci kapanınca (15 sn gecikmeyle) tüm değişiklikler geri alınır.
Launcher adresleri beyaz listededir (`steam`, `com.epicgames.launcher`, `uplay`).

## Genel Optimizasyon (sistem geneli)

Oyundan bağımsız tek düğme: **Genel Optimizasyonu Uygula** / **Geri Al** (sol menü, kütüphane araç çubuğu).
Oyun kapanınca geri alınmaz; siz geri alana kadar (yeniden başlatmalar dahil) etkin kalır. Başlık çubuğunda
"Genel optimizasyon etkin" rozeti görünür. Geri alma yalnızca bu değişiklikleri kapsar; oyun oturumları ve `.ini`
yamaları etkilenmez. Tekrar uygulamak yalnızca henüz değişmemiş öğeleri ekler (orijinal durumlar korunur).

| Grup | Ne yapar |
|---|---|
| Telemetri | DiagTrack + dmwappushservice, CEIP görevleri |
| Gizlilik (Kayıt Defteri) | Reklam kimliği, kişiye özel deneyimler, geri bildirim istekleri, `AllowTelemetry` ilkesi |
| Oyun performansı | Oyun Modu açık, Game DVR kapalı (varsayılan kapalı seçenek), seçili arka plan uygulamalarını kapat |
| Gelişmiş (yalnızca Gelişmiş Mod) | Yüksek Performans güç planı, onaylı ETW oturumları, onaylı analitik alan adları |

Kayıt Defteri ayarları yalnızca `KnownTargets.RegistryTweaks` kataloğundan yazılabilir; orijinal değer, türü ve
anahtarın var olup olmadığı yedeklenir. HKCU ayarları uygulamayı yükselten kullanıcı hesabına yazılır.

## Otomatik güncelleme (GitHub Releases)

Tek dosyalık exe'yi istediğiniz yere (ör. masaüstü) koyun; sonraki sürümler kendiliğinden gelir:

1. Açılışta (Ayarlar › Güncellemeler › *Güncellemeleri otomatik yükle* açıksa) `api.github.com` üzerinden bu deponun
   son Release'i sorgulanır. Kişisel veri gönderilmez; yalnızca genel bir User-Agent kullanılır.
2. Daha yeni bir sürüm varsa `GameTelemetryOptimizer-v<sürüm>-win-x64.exe` indirilir ve şunlar doğrulanır:
   GitHub'ın verdiği **SHA-256 özeti**, dosya boyutu, PE imzası (`MZ`) ve dosyanın içindeki ürün sürümünün Release
   etiketiyle eşleşmesi. Yalnızca HTTPS ve GitHub alan adları kabul edilir; taslak ve ön sürümler yok sayılır.
3. Çalışan exe `.old` olarak yeniden adlandırılır, yenisi **aynı yere aynı adla** konur (kısayollar bozulmaz) ve
   uygulama yeni sürümle yeniden başlar. Bir adım başarısız olursa eski dosya geri konur; `.old` sonraki açılışta silinir.
4. İzlenen bir oyun oturumu varken güncelleme yapılmaz (uygulanan ayarların geri alınması yarıda kalmasın diye).

Elle denetleme: **Hakkında › Güncellemeler › Denetle**. Geliştirme derlemeleri (`dotnet run`, çok dosyalı çıktı)
kendini güncellemez. Yeni sürüm yayınlamak için `Directory.Build.props` içindeki `Version` artırılır,
`.\build-release.ps1` çalıştırılır ve exe `v<sürüm>` etiketli bir GitHub Release'e eklenir.

## Arayüz

Windows 11 Fluent tasarımı ([WPF-UI](https://github.com/lepoco/wpfui)): Mica arka plan, NavigationView, kartlar,
ToggleSwitch, Fluent diyaloglar ve bildirimler; sistemin açık/koyu temasını ve vurgu rengini canlı izler.
Windows 10'da Mica yerine düz arka plan kullanılır.

## Modlar

**Standart (varsayılan):** DiagTrack + dmwappushservice durdur/devre dışı, CEIP görevleri, kullanıcı onaylı
crash-reporter süreçleri (yalnızca oyunun kurulum klasörü altındakiler; `MonitorOnly` / `LowerPriority` / `Terminate`),
arka plan/overlay uygulamalarını kapatıp oyundan sonra yeniden açma.

**Gelişmiş (varsayılan KAPALI, Ayarlar'daki onay kutusu + uyarı diyaloğu):**
- `.ini/.cfg/.json` telemetri bayrakları (önizle → onayla → yedekle → yamala; hata olursa anında geri yükle)
- hosts (önerilen) veya Firewall ile **kullanıcı onaylı** analitik alan adı engelleme + **Ağ Engellerini Kaldır (Acil)**
- ETW oturumu durdurma, oyun önceliği / affinity, Yüksek Performans güç planı

**Çift kapı:** Gelişmiş bölüm UI'da `Collapsed` olmakla kalmaz; `OptimizationEngine` ayar kapalıyken gelişmiş hiçbir işlemi
çalıştırmaz (`AdvancedModeDisabledException`). Mod kapatılırken aktif gelişmiş değişikliklerin tümü geri alınır.

## Derleme ve çalıştırma

> Geliştirme ipucu (yalnızca Debug derlemesi): `GTO_UI_PREVIEW=1` ortam değişkeniyle uygulama yönetici yetkisi
> istemeden açılır, otomatik oyun izleme başlatılmaz ve durum dosyalarına yazılmaz — arayüzü denemek içindir.
> Bu modda "Optimize Et ve Başlat"a basmayın; yetki olmadığı için işlemler başarısız olur.

```powershell
dotnet build GameOptimizer.sln                                   # net10 + net11
dotnet test tests/GameOptimizer.Tests                            # testler iki runtime'da da çalışır
dotnet run --project src/GameOptimizer.App -f net10.0-windows    # UAC istemi çıkar; uygulama kendini yükseltir
```

Çoklu hedefte `dotnet run` için `-f` gerekir (`net11.0-windows` da seçilebilir).
Yalnızca tek hedef derlemek için: `dotnet build -p:GtoSingleTarget=net10.0`.

Runtime'ı kurulu olmayan bir makineye dağıtım için kendi içinde (self-contained) yayın:

```powershell
dotnet publish src/GameOptimizer.App -f net10.0-windows -r win-x64 --self-contained -c Release
```

## Bilinen sınırlar (bilinçli tasarım kararları)

- **Yapılandırma yamaları açılışta okunur.** Oyun dışarıdan başlatıldığında yama bir sonraki açılışta etkili olur;
  "Oyunu Başlat" kullanıldığında oyundan önce uygulanır. Varsayılan Unreal kuralları oyun okumuyorsa etkisizdir
  (ama zararsızdır ve geri alınabilir). Unity analitiği genelde dosyada tutulmaz — ağ filtreleme kullanın.
- **ETW:** Durdurulan bir oturum genel olarak aynı sağlayıcılarla yeniden oluşturulamaz. Sahibi bilinen oturumlar sahibi
  servis yeniden başlatılarak, AutoLogger oturumları Windows yeniden başlatıldığında geri gelir.
- **Firewall IP bazlıdır;** CDN arkasındaki IP'ler başka servislerle paylaşılabilir. Varsayılan yöntem hosts'tur.
- **Bazı CEIP görevleri SYSTEM sahipliğindedir** ve yönetici için bile "Erişim engellendi" verebilir; bu durumda kayıt
  `ApplyFailed` olur ve hiçbir şey değişmez.
- Anti-cheat korumalı oyunlar öncelik/affinity değişikliğini reddedebilir; uygulama bunu zorlamaz.
- Online oyunlarda analitik engelleme yayıncının hizmet koşullarıyla çelişebilir — sorumluluk kullanıcıdadır.

## Lisans

Copyright © 2026 **ŞERO Teknoloji**. [Apache License 2.0](LICENSE) ile lisanslanmıştır — ayrıntılar için [NOTICE](NOTICE).

Kullanılan üçüncü taraf bileşenler (WPF-UI, CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection,
System.ServiceProcess.ServiceController, .NET Runtime) MIT lisanslıdır; tam liste, telif satırları ve lisans metinleri
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) dosyasındadır. Bu üç dosya dağıtım paketine de eklenir ve
uygulamadaki **Hakkında** sayfasında ayrı sekmelerde gösterilir.
