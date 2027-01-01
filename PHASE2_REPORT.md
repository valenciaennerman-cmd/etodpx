# EtoDPX Next — Faz 2, Faz 2.1 & Faz 2.2: DNS AdBlocker ve Win32 Sertleştirme Raporu

**Tarih:** 1 Ocak 2027  
**Hedef Platform:** Windows 10 / 11 x64 (kutudan çıkan `.NET Framework 4.8` / C# 5 `csc.exe`, sıfır harici NuGet/DLL bağımlılığı)  
**Temel Commit:** `565e1d5` (+ korunan Faz 0 çalışma ağacı üzerine Faz 2, Faz 2.1 ve Faz 2.2 Win32 yaşam döngüsü/protokol sertleştirmesi)

---

## 1. Kapsam, Korunan Dosyalar ve Başlangıç Doğrulaması

### 1.1 Ürün Kapsamı ve SplitWire-Turkey Karşılaştırması
- **`SplitWire-Turkey` (`cagritaskn/SplitWire-Turkey`)** çoklu araç paketleyen geniş kapsamlı bir istemcidir: Zapret/GoodbyeDPI/ByeDPI profilleri, WireSock/Cloudflare WARP (WireGuard tüneli), sanal TUN adaptörü, kalıcı arka plan servisleri ve çok sekmeli GUI içerir.
- **`EtoDPX Next`** ise bilinçli olarak yalnızca **iki çekirdek işleve** odaklanır:
  1. **Mevcut DPI Motoru (`src/engine/*`, `src/ui/*`, `src/Config.cs`, `src/Program.cs`, `etodpx.conf`):** Çekirdek içi WinDivert filtrelemesiyle yalnızca bağlantı kurulum paketlerine dokunan, sıfır tahsisli mevcut motor (**bu dosyalarda `git diff` tam `0` bayttır; `build-terminal.cmd` içinden `tools/localize.py` çağrısı da kaldırılarak korunan dosyalara dolaylı yazım dahi engellenmiştir**).
  2. **Ölçeklenebilir ve Sertleştirilmiş DNS Tabanlı AdBlocker (`src/adblock/*`, `src/terminal/*`):** WireGuard, VPN tüneli, harici sunucu, telemetri, sorgu günlüğü veya performans gösterge paneli eklenmeden yerel DNS filtreleme, süreç içi Win32 geçici (`REG_OPTION_VOLATILE`) NRPT yönetimi, sıfır soket miraslı `CreateProcessW` çökme bekçisi, sürekli aktif arka plan STA Win32 mesaj döngüsü, Windows 11 uyumlu Keep-Alive DoH havuzu ve sade Türkçe terminal.

### 1.2 Faz 0 Başlangıç Durumunun Bağımsız Doğrulaması
Geliştirme öncesinde çalışma ağacındaki Faz 0 başlangıç durumu bağımsız olarak derlenmiş ve doğrulanmıştır:

| Başlangıç Kontrolü | Raporlanan (Faz 0) | Bağımsız Ölçümümüz | Durum |
|---|---|---|---|
| Mevcut DPI ve çekirdek öz testleri (`SelfTest.cs`) | 213 / 213 | **213 / 213** (`kalan: 0`) | Doğrulandı |
| İzole AdBlocker ve terminal C# testleri (`TestDns.cs`) | 58 / 58 | **58 / 58** | Doğrulandı |
| NRPT kurtarma simülasyonu (`TestPolicy.ps1`) | 10 / 10 | **10 / 10** | Doğrulandı |
| **Toplam Başlangıç Kontrolü** | **281** | **281 / 281** | **Doğrulandı** |
| İzole boşta çalışma kümesi (`--izole`, 24 kural) | 21,8 MiB | **21,79 MiB** (Özel: `18,30 MiB`) | Doğrulandı |
| Başlangıç listesi (`adblock.txt`) ve kapasite sınırı | 24 ad / 256 kural | **24 ad / `MaxRules = 256` (128 KB)** | Doğrulandı |
| İzole VM varlığı (Hyper-V / VirtualBox / VMware / QEMU) | Doğrulanmamış | **Ana makinede VM bulunamadı** | O tarihte bekliyordu; Faz 3'te ana makinede canlı doğrulandı (Bölüm 5) |

---

## 2. Faz 2.1 ve Faz 2.2 Denetim Bulgularının Kapatılması

### 2.1 Faz 2 → Faz 2.1 Mimari Geçişi
Alan adı başına NRPT kuralı yazan Faz 0 prototipi yerine tek kök geçici NRPT (`.` → `"127.0.0.1"`) + süreç içi `DnsSink` mimarisi seçilmiş; Faz 2.1'de `powershell.exe` alt süreci kaldırılarak `advapi32.dll` `RegCreateKeyExW(..., REG_OPTION_VOLATILE)`, `ConfigOptions = 0x8` son yazım sırası, `"127.0.0.1"` tek sunucu (`ServerPriorityTimeLimit` 15 dk fail-open engeli), `--koruyucu <PID>` çökme bekçisi, `GetBestInterface` / `DohInterfaceSettings` okuyucusu, HTTP/1.1 Keep-Alive `SslStream` havuzu ve RFC 5452 soru doğrulaması devreye alınmıştır.

### 2.2 Faz 2.1 Delta Denetiminde Tespit Edilen Riskler ve Faz 2.2 Çözümleri

Faz 2.1 üzerinde yapılan salt okunur delta denetiminde tespit edilen **4 yüksek** ve **5 orta** önemdeki çalışma zamanı riski Faz 2.2'de aşağıdaki mühendislik çözümleriyle kapatılmıştır:

| # | Faz 2.1 Delta Denetim Bulgusu | Faz 2.2 Kalıcı Mühendislik Çözümü | Doğrulayan Kaynak / Test |
|---|---|---|---|
| **1** | **Konsol kipinde `Console.ReadKey` blokajı nedeniyle `SessionEnding` / `PowerModeChanged` iletilerinin işlenmemesi ve `WM_QUERYENDSESSION` erken temizliği:** Ana STA iş parçacığı konsol okumasında blokluyken oturum kapatma ve uyku dönüşü olayları düşüyor; iptal edilen kapanışta ise erken temizlik korumayı kapatıyordu. | **[NativeNrpt.cs](src/adblock/NativeNrpt.cs)** ve **[Terminal.cs](src/terminal/Terminal.cs)** içinde uygulama açılır açılmaz ayrı bir arka plan STA iş parçacığında (`EtodpxLifecycleStaPump`) sürekli aktif kalan **`LifecycleMessagePump` / `ShutdownMessageForm`** başlatıldı (hem konsol hem tepsi kipinde kesintisiz yaşar). `WM_QUERYENDSESSION` erken temizlik yapmadan `1` döner; gerçek temizlik yalnızca **`WM_ENDSESSION` (`wParam != 0`)** geldiğinde çalışır. Uyku / Hızlı Başlangıç dönüşleri aynı pencereden **`WM_POWERBROADCAST` (`PBT_APMRESUMEAUTOMATIC = 0x12`, `PBT_APMRESUMESUSPEND = 0x07`)** ile yakalanır. `SetProcessShutdownParameters` ile ana sürece **`0x3FF`** (erken bildirim), `--koruyucu` bekçisine **`0x100`** (geç sonlanma) önceliği verildi. | `NativeNrpt.cs`, `Terminal.cs` / `TestPhase2.cs` Bölüm 14 (`SendMessageW` ile çapraz iş parçacığı doğrulaması) |
| **2** | **Soket tanıtıcılarının bekçiye miras kalması (`bInheritHandles=TRUE`) ve hatalı `Start`/`Stop` bekçi sıralaması:** Port 53 ve DoH soketleri bekçiye geçiyor; bekçi NRPT yazıldıktan sonra başlıyor ve `Stop()` sırasında `Restore()` öncesinde kapatılıyordu. | **[DnsSink.cs](src/adblock/DnsSink.cs)** ve **[DnsUpstream.cs](src/adblock/DnsUpstream.cs)** içindeki tüm UDP/TCP/DoH soketlerine oluşturulduğu anda `SetHandleInformation(handle, HANDLE_FLAG_INHERIT, 0)` uygulandı. Bekçi `Process.Start` yerine doğrudan Win32 **`CreateProcessW(..., bInheritHandles: false, CREATE_NO_WINDOW)`** (`GuardianProcessSession`) ve benzersiz `--oturum` belirteciyle başlatıldı (`hThread` anında kapatılır, `hProcess` güvenle yönetilir). **`Start` sırası:** 1) `DnsSink` bağla → 2) Bekçiyi başlat ve `OpenProcess(SYNCHRONIZE)` sonrası `Ready` olayını (`<= 2000 ms`) bekle (`OpenProcess` başarısızsa bekçi NRPT'ye dokunmadan kod `3` ile çıkar; bekçi hazır olmazsa `Start` NRPT yazmadan `DnsSink`'i kapatıp hata fırlatır) → 3) NRPT yaz. **`Stop` sırası:** ÖNCE `_policy.Restore()`, YALNIZCA başarılıysa `StopGuardianLocked()`; `Restore()` hata verirse bekçi canlı bırakılır. `EmergencyStop` kilitsiz dalındaki yarışlı bekçi erişimi kaldırıldı. | `NativeNrpt.cs`, `AdBlocker.cs`, `DnsSink.cs`, `DnsUpstream.cs` / `TestPhase2.cs` Bölüm 14 (`GetHandleInformation == 0`, 5x hızlı `Stop/Start`, `Restore` hatasında canlı bekçi, sahte PID kod `3`) |
| **3** | **`REG_OPTION_VOLATILE` `disposition` kontrolsüzlüğü, Faz 0 `Sort-Object` damga uyumsuzluğu ve `Dnscache` bildirimi:** Var olan kalıcı anahtar sessizce yeniden açılabiliyor; Faz 0 sıralama farkı `Restore`'u kilitleyebiliyor ve yalnızca önbellek temizleniyordu. | **[NativeNrpt.cs](src/adblock/NativeNrpt.cs)** içinde oluşturma öncesi aynı adlı alt anahtar silinir ve `RegCreateKeyExW` dönüşünde **`disposition == REG_CREATED_NEW_KEY (1)`** doğrulanır. `Restore()` içinde alt anahtar adı, `DisplayName` veya `Comment` alanı `EtoDPX` / `etodpx` sahiplik önekini taşıyan tüm eski/bozuk kurallar kilitlenmeden silinir; yabancı kurallara (VPN `.vpn.internal`, kurumsal NRPT, GPO) dokunulmaz. Yazma ve silme sonrasında `DnsFlushResolverCache()` yanında `Dnscache` servisine best-effort **`SERVICE_CONTROL_PARAMCHANGE (0x06)`** gönderilir. | `NativeNrpt.cs` / `TestPhase2.cs` Bölüm 9 (çekirdek `ERROR_CHILD_MUST_BE_VOLATILE = 1021` + `REG_CREATED_NEW_KEY` + Faz 0 `Sort-Object` testi) |
| **4** | **TCP zaman aşımı sonrası yanıt tamponu paylaşımı, erken `SemaphoreSlim(128)` salımı ve çevrimdışı UDP blokajı:** Zaman aşımına uğrayan TCP sorgusu sonraki yanıtı bozabiliyor, semafor görev bitmeden bırakılıyor ve ağ yokken `Refresh()` UDP alım döngüsünü blokluyordu. | **[DnsSink.cs](src/adblock/DnsSink.cs)** TCP döngüsünde her izinli sorgu için izole yanıt tamponu ayrılır. `SemaphoreSlim(128)` yuvası `Task.WhenAny` zaman aşımında değil, yalnızca alttaki `forwardTask` gerçekten sonlandığında (`ContinueWith` + referans sayaçlı `CancellationTokenSource`) serbest bırakılır. **[DnsUpstream.cs](src/adblock/DnsUpstream.cs)** içinde uç listesi boşken senkron `Refresh()` çağrılmaz; en fazla **3 saniyede bir** arka plan iş parçacığında yenilenir. | `DnsSink.cs`, `DnsUpstream.cs` / `TestPhase2.cs` Bölüm 14 (TCP 1. sorgu zaman aşımı + gecikmeli `0xFE` yazımı altında 2. sorgu bütünlüğü ve `127 → 128` semafor kanıtı) |
| **5** | **DoH havuzuna RFC 5452 öncesi iade, karışık listede düz UDP'ye düşüş ve özel IP'lere `doh_template` uygulanması:** RFC 5452 kontrolü havuza iadeden sonra yapılıyor, `[1.1.1.1 DoH, 192.168.1.1 UDP]` listesinde DoH hatasında düz UDP'ye düşülüyor ve özel `doh_template` modem IP'lerine uygulanıyordu. | **[DnsUpstream.cs](src/adblock/DnsUpstream.cs)** içinde `PostDnsMessageAsync` bağlantıyı havuza koymadan ÖNCE hem okunmamış artık bayt olmadığını (`BufPos == BufLen`) hem de **RFC 5452 soru bölümü eşleşmesini** doğrular; aksi halde bağlantıyı `Dispose` eder. Üst listede en az bir DoH ucu etkinse düz metin UDP/TCP uçlarına **asla düşülmez** (`anyDohActive`). `adblock.conf` `doh_template` / `ForceDohFromConfig` ayarları `192.168.x.x`, `10.x.x.x`, `172.16-31.x.x`, `169.254.x.x`, `100.64-127.x.x`, `fe80::`, `fc00::/7` adreslerine uygulanmaz. `DohInterfaceSettings` altında `DohFlags != 0` veya geçerli HTTPS `Template` varlığı `NetworkRepair.cs` ile uyumlu biçimde tanınır. | `DnsUpstream.cs` / `TestPhase2.cs` Bölüm 14 (karışık `[DoH 503, düz UDP]` sıfır sızıntı, RFC 5452 havuz tahliyesi, özel IP hariç tutma, `DohFlags = 0x4`) |

---

## 3. Faz 2.2 Mimari Özeti

### 3.1 Veri Yapısı ve Kural Motoru (`DomainRules.cs`)
- **`CompactDomainSet`:** Alan adlarını `[1 bayt uzunluk][küçük harf ASCII/Punycode baytları]` biçiminde `64 KiB` parçalı `byte[][]` arenalarda, açık adreslemeli özet tablosunu `64 KiB` (`16.384 x int`) parçalı dizilerde tutar (`< 85.000` bayt LOH eşiği, sorgu sıcak yolunda sıfır `string` tahsisi).
- **Biçimler:** Düz alan adı, joker (`*.alan.com`, `.alan.com`), izin (`!izin.alan.com`), AdBlock (`||alan.com^`, `@@||izin.alan.com^`), `hosts` (`0.0.0.0` / `127.0.0.1`; `localhost` korumalı), çift yönlü IDN ↔ Punycode (`xn--`) ve alt çizgili (`_telemetry`, `_adserver`) etiketler desteklenir.

### 3.2 Win32 Yaşam Döngüsü, Geçici NRPT ve Çökme Bekçisi (`NativeNrpt.cs`, `AdBlocker.cs`, `Terminal.cs`)
1. **Sürekli Aktif Arka Plan STA Penceresi (`LifecycleMessagePump`):** Konsol `Console.ReadKey` üzerinde blokluyken de `WM_QUERYENDSESSION` (erken temizlik yapmadan onay), `WM_ENDSESSION` (`wParam != 0` anında zaman sınırlı süreç içi NRPT temizliği) ve `WM_POWERBROADCAST` (uyku/Fast Startup dönüşünde üst DNS ve NRPT sağlık denetimi) mesajlarını işler.
2. **Sıfır Tanıtıcı Mirası ve Kapanış Önceliği:** Tüm soketlerde `HANDLE_FLAG_INHERIT = 0` zorunludur; `--koruyucu` bekçisi `CreateProcessW(..., bInheritHandles: false, CREATE_NO_WINDOW)` ile başlatılır. Ana süreç `0x3FF`, bekçi `0x100` kapanış önceliğine sahiptir.
3. **Sıralı Başlatma ve Durdurma:** Dinleyiciler açılır → bekçi `OpenProcess(SYNCHRONIZE)` sonrası `Ready` verir → `REG_OPTION_VOLATILE` + `REG_CREATED_NEW_KEY` ile NRPT (`ConfigOptions = 0x8` en son, yalnızca `"127.0.0.1"`) yazılır → `DnsFlushResolverCache()` + `SERVICE_CONTROL_PARAMCHANGE` gönderilir. Durdurmada önce NRPT silinir, yalnızca silme başarılı olduktan sonra bekçi ve dinleyiciler kapatılır.

### 3.3 Reklam Listesi Yönetimi ve Lisanslar (`BlocklistManager.cs`)

| Kaynak | Yaklaşık Boyut / Kural | Lisans | Değerlendirme Kararı |
|---|---|---|---|
| **HaGeZi Multi PRO** (`wildcard/pro-onlydomains.txt`) | ~4,7 MiB / **~250.000+** kök alan adı | **GPL-3.0** | **Varsayılan uzak güncelleme kaynağı (`--guncelle` / `--guncelle pro`).** Benchmark'ta `188,9 ms` yükleme ve `9,07 MiB` tablo belleğiyle doğrulandı. GPL-3.0 olduğu için MIT depoya gömülmez; kullanıcı komut verdiğinde indirilir. |
| **HaGeZi Multi LIGHT** (`wildcard/light-onlydomains.txt`) | ~2,0 MiB / **102.147** kök alan adı | **GPL-3.0** | **`--guncelle light`** veya `adblock.conf` (`source_url = light`) ile seçilebilen hafif kademe. |
| **HaGeZi Multi ULTIMATE** (`wildcard/ultimate-onlydomains.txt`) | ~6,0 MiB / **~330.000+** kök alan adı | **GPL-3.0** | **`--guncelle ultimate`** veya `adblock.conf` (`source_url = ultimate`) ile seçilebilen sıkı kademe. |
| **StevenBlack/hosts** (`master/hosts`) | ~2,6 MiB / **85.916** alan adı | **MIT** | MIT lisanslı alternatif; `0.0.0.0` hosts ayrıştırıcısıyla tam uyumlu (`--guncelle https://...`). |

---

## 4. Test ve Ayrıştırılmış Geliştirici Benchmark Sonuçları

### 4.1 Otomatik Regresyon ve Faz 2.2 Sertleştirme Testleri

| Test Paketi | Komut | Geçen | Başarısız | Durum |
|---|---|---|---|---|
| **Mevcut Öz Test (DPI + Çekirdek)** | `tools\selftest\build-selftest.cmd` | **213** | 0 | **PASS** |
| **Mevcut Faz 0 C# Regresyonu** | `tools\adblock\test-adblock.cmd` (`[1/4]`) | **58** | 0 | **PASS** |
| **Mevcut Faz 0 İlke Regresyonu** | `tools\adblock\test-adblock.cmd` (`[2/4]`) | **10** | 0 | **PASS** |
| *Mevcut Temel Toplam* | | ***281*** | *0* | ***PASS*** |
| **Faz 2 + 2.1 + 2.2 + 3 Üretim Sertleştirme C# Paketi** | `tools\adblock\test-adblock.cmd` (`[3/4]`) | **156** | 0 | **PASS** |
| **Eski NRPT Betik Regresyon Simülasyonu** | `tools\adblock\test-adblock.cmd` (`[4/4]`) | **14** | 0 | **PASS** |
| *Yeni Faz 2 / 2.1 / 2.2 / 3 Toplam* | | ***170*** | *0* | ***PASS*** |
| **Genel Otomatik Test Toplamı** | | **451** | **0** | **PASS** |
| **Canlı Windows 11 `HKLM` NRPT + `WinDivert` + `taskkill /F` Kabulü** | `tools\adblock\verify-live-win11.ps1` | **34** | 0 | **PASS** |

**Faz 2.2 kapsamında eklenen gerçek üretim yolu kanıtları (`TestPhase2.cs` Bölüm 9 & 14):**
- Önceden var olan kalıcı (non-volatile) anahtarın silinip `REG_CREATED_NEW_KEY (1)` ile yeniden oluşturulduğunun ve Windows NT çekirdeğinin alt anahtar denemesine **`ERROR_CHILD_MUST_BE_VOLATILE (1021)`** döndürdüğünün doğrudan çekirdek kanıtı.
- Faz 0 `Sort-Object` farklı sıralamalı tireli eski EtoDPX kuralının `Restore()` sırasında hata fırlatmadan temizlendiğinin ve yabancı `.vpn.internal` kuralının korunduğunun testi.
- Doğrudan üretim `AdBlocker.Start()` → `CreateProcessW(bInheritHandles: false)` bekçi el sıkışması → dinleyici soketlerinde Win32 `GetHandleInformation` ile `HANDLE_FLAG_INHERIT == 0` doğrulaması → 5x hızlı `Stop()/Start()` döngüsü → `Restore()` hatasında bekçinin canlı bırakılması → geçersiz PID (`OpenProcess` hatası) durumunda bekçinin canlı NRPT'ye dokunmadan kod `3` ile çıkması.
- Arka plan STA `LifecycleMessagePump` penceresine çapraz iş parçacığından gerçek Win32 `SendMessageW` ile gönderilen `WM_QUERYENDSESSION` (erken temizlik yok), `WM_POWERBROADCAST` (`PBT_APMRESUMEAUTOMATIC`) ve `WM_ENDSESSION` (`wParam = 1`) doğrulaması.
- Karışık `[DoH (HTTP 503), düz UDP]` listesinde düz UDP casus sunucusuna **0 paket** sızdığının, RFC 5452 hatası veren DoH bağlantısının Keep-Alive havuzundan tahliye edildiğinin ve özel `doh_template` değerinin özel/yerel modem IP'lerine uygulanmadığının doğrulaması.
- Kalıcı TCP bağlantısında `1200 ms` bütçesini aşan ve gecikmeli olarak eski tampona `0xFE` yazan 1. sorgunun ardından aynı TCP akışındaki 2. sorgunun tamponunun hiç bozulmadan temiz çözüldüğünün ve `SemaphoreSlim(128)` yuvasının yalnızca 1. görev gerçekten bittiğinde (`127 → 128`) bırakıldığının doğrulaması.

---

### 4.2 Geliştirici Benchmark Sonuçları (`tools\adblock\bench-adblock.cmd`)

#### 1) İzole Terminal Boşta Çalışma Kümesi ve CPU (5 Saniye Boşta, Arka Plan STA Mesaj Döngüsü Aktif, Zorunlu `GC.Collect` Yok)

| Sürüm ve Kural Sayısı | Çalışma Kümesi (Working Set) | Özel Bellek (Private) | 5 sn Boşta CPU Farkı | Açıklama |
|---|---|---|---|---|
| **Faz 0 Prototipi (24 kural, sınır 256)** | 21,79 MiB | 18,30 MiB | 0,0 ms | Başlangıç referansı |
| **Faz 2.2 (24 kural)** | **25,88 MiB** | **22,15 MiB** | **0,0 ms** | Arka plan STA Win32 mesaj penceresi dahil sıfır boşta CPU |
| **Faz 2.2 (100.000 kural)** | **49,86 MiB** | **45,11 MiB** | **0,0 ms** | Kalıcı tablo: `3,88 MiB` + doğal GC bekleyen soğuk okuma dizgeleri |
| **Faz 2.2 (500.000 kural)** | **124,06 MiB** *(yük altında GC sonrası `52,13 MiB`)* | **121,50 MiB** | **0,0 ms** | Zorunlu bloklayıcı `GC.Collect` yok; kalıcı tablo belleği **`18,63 MiB`** |

#### 2) ÖLÇÜM A — Yerel Engelleme Sıcak Yolu (`%100` Gerçek `NXDOMAIN` Yanıtları, 16 İş Parçacığı, 40.000 UDP Sorgusu)

| Kural Ölçeği | Liste Yükleme Süresi | Kalıcı Kural Tablosu Belleği | Bellek İçi Eşleşme (`BlocksAsciiLower`) | Yerel UDP `NXDOMAIN` Gecikmesi (`ort / p50 / p95 / p99`) | Yerel `NXDOMAIN` Kapasitesi | Yük Altı CPU | Yük Altı Çalışma Kümesi |
|---|---|---|---|---|---|---|---|
| **24 kural** | 7,9 ms | ~0,00 MiB (<16 KiB) | 81 ns (~12,3M/sn) | `0,034 / 0,028 / 0,058 / 0,087 ms` | **79.472 QPS** | %13,8 | 31,20 MiB |
| **100.000 kural** | 58,4 ms | **3,88 MiB** | 84 ns (~12,0M/sn) | `0,032 / 0,024 / 0,057 / 0,088 ms` | **83.187 QPS** | %13,8 | 35,66 MiB |
| **242.633 kural** *(HaGeZi Pro ölçeği)* | 188,9 ms | **9,07 MiB** | 83 ns (~12,0M/sn) | `0,032 / 0,024 / 0,059 / 0,089 ms` | **78.204 QPS** | %11,8 | 41,97 MiB |
| **500.000 kural** | 407,4 ms | **18,63 MiB** | 81 ns (~12,3M/sn) | `0,031 / 0,025 / 0,057 / 0,095 ms` | **81.074 QPS** | %13,1 | 52,13 MiB |

#### 3) ÖLÇÜM B — Gecikmeli Üst Sunucu İzinli Sorgu Yolu (`100.000` Aktif Kural + `64` Eşzamanlı İzinli Sorgu x `3` Dalga = `192` Sorgu)

| Üst Çözümleyici ve Yapay Ağ RTT | Toplam Duvar Süresi (192 Sorgu) | Etkin İzinli Kapasite | İzinli Sorgu Gecikmesi (`ort / p50 / p95 / p99`) | TLS El Sıkışma / Bağlantı Yeniden Kullanımı | Hata / Tıkanma |
|---|---|---|---|---|---|
| **UDP Üst Sunucu (`30 ms` RTT)** | 199,5 ms | **963 QPS** | `49,99 / 46,02 / 80,24 / 80,65 ms` | — (UDP) | **0 hata** |
| **Keep-Alive DoH (`30 ms` RTT, 8 sıcak TLS soketi)** | 853,5 ms | **225 QPS** | `160,44 / 154,50 / 263,25 / 309,58 ms` | **196 sorguda 8 TLS el sıkışması (%95,9 yeniden kullanım)** | **0 hata** |
| **UDP Üst Sunucu (`80 ms` RTT)** | 318,3 ms | **603 QPS** | `99,53 / 99,55 / 107,85 / 108,10 ms` | — (UDP) | **0 hata** |
| **Keep-Alive DoH (`80 ms` RTT, 8 sıcak TLS soketi)** | 2.249,7 ms | **85 QPS** | `421,89 / 462,39 / 743,44 / 753,50 ms` | **196 sorguda 8 TLS el sıkışması (%95,9 yeniden kullanım)** | **0 hata** |

---

## 5. Bilinen Sınırlar ve Kalan Adımlar

1. **Canlı Windows 11 kabul testi: `PASS` (1 Ocak 2027).** [verify-live-win11.ps1](tools/adblock/verify-live-win11.ps1) Yönetici yetkisiyle ana makinede (sanal makine değil) koşuldu; 34 canlı kontrolün tamamı geçti. `102.147` kurallık HaGeZi Multi LIGHT, `43,37 MiB` canlı çalışma kümesi, `310 ms` etkin NRPT algılama, `taskkill /F` sonrası `12 ms` bekçi kurtarması, DPI × AdBlocker `00/10/01/11` durumları, sıfır yetim anahtar ve süreç. Ayrıntı: [PHASE3_LIVE_REPORT.md](PHASE3_LIVE_REPORT.md).
   - **Bu koşuda bulunan ve giderilen hata:** Bekçiye `\` ile biten günlük dizini kaçışsız tırnakla veriliyordu; bekçi, ana süreç ölünce NRPT'yi silmeden çöküyordu. Argümanlar artık Windows kuralına göre kaçışlanıyor ve `TestPhase2.cs` gerçek `etodpx-terminal.exe` ile uçtan uca sınıyor.
   - **Canlı sınanmayanlar:** Oturum kapatma / yeniden başlatma, uyku dönüşü, ağ adaptörü değişimi, tepsi kipi, Windows 10. Bunların ilk üçü yalnızca benzetimle sınandı. DPI durumları canlıda motorun açılması ve `github.com` HTTPS erişimiyle doğrulandı; engelli bir sitenin aşılması ayrıca ölçülmedi.
2. **DHCP / Varsayılan İSS DNS ve Şifreli DNS İlişkisi:** `DnsUpstream` kullanıcının ağ ayarlarını izinsiz değiştirmez; adaptörde Windows 11 DoH etkinse (veya EtoDPX **Tek tıkla düzelt** ya da `adblock.conf` ile DoH seçilmişse) şifreli RFC 8484 DoH kullanır ve artık karışık listelerde düz metin UDP'ye asla düşmez. İSS düzeyinde DNS zehirlemesi olan düz DHCP hatlarında şifreli DNS için ana uygulamadaki **Tek tıkla düzelt** akışı veya Windows şifreli DNS ayarı kullanılmalıdır.
3. **Tarayıcı İçi Bağımsız DoH, Birinci Taraf Reklamlar ve `nslookup.exe`:** Tarayıcı işletim sistemi DNS'i yerine kendi bağımsız DoH istemcisini kullanıyorsa yerel NRPT katmanını atlayabilir; aynı alan adından (`*.googlevideo.com` vb.) sunulan birinci taraf reklamlar DNS katmanında ayrılamaz; `nslookup.exe` kendi ham soketini kullandığı için canlı doğrulamada `Resolve-DnsName` ve gerçek uygulamalar kullanılmalıdır.
