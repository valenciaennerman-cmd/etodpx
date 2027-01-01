# EtoDPX Next — Faz 4: Kapsamlı Güvenlik Sertleştirmesi, Fuzzing, Soak Testi ve Yayın Doğrulaması Raporu

**Tarih:** 1 Ocak 2027  
**Hedef Platform:** 64 bit Windows 10 / Windows 11 (`.NET Framework 4.8` yerleşik `csc.exe`, C# 5, `/platform:x64`, sıfır harici NuGet/DLL bağımlılığı)  
**Genel Durum:** `PASS` *(Tüm derleme, regresyon, 5.650+ vektör fuzzing, 13 dakikalık 508.032 paketlik soak testi, OPSEC ve temiz klon yayın kapıları sıfır hatayla doğrulandı)*

---

## 1. Kapsam ve Korunan Çekirdek Bütünlüğü

- **Korunan Çekirdek Dosyalar (`0` Bayt Fark):** Mevcut DPI motoru ve WPF arayüzünü oluşturan `src/engine/*`, `src/ui/*`, `etodpx.conf`, `src/Config.cs` ve `src/Program.cs` dosyalarına hiçbir şekilde dokunulmamıştır (`git diff` çıktısı tam **`0` bayt**).
- **Minimal Monokrom Terminal Disiplini:** `src/terminal/Terminal.cs` içindeki monokrom TUI şablonu (`ETODPX`, `1 DPI`, `2 DNS AdBlocker`, `AÇIK/KAPALI` sürgüleri ve `1 Aç/Kapat    2 Aç/Kapat    B Arka Plan    Q Çıkış` alt satırı) birebir korunmuş; ekrana sayaç, grafik, bellek bilgisi veya log akışı eklenmemiştir.

---

## 2. Faz A — OPSEC ve Kişisel Veri / GUID Sızıntı Temizliği

Depodaki tüm `.md`, `.ps1`, `.cmd`, `.cs`, `.txt` ve `.conf` dosyaları yerel kullanıcı yolları, makine/kullanıcı adları, özel ağ/VPN alan adları, yerel NRPT Kayıt Defteri GUID değerleri ve MAC adreslerine karşı taranmıştır:

1. **Yerel NRPT GUID Maskelemesi:** `PHASE3_LIVE_REPORT.md` içinde başlangıç/bitiş anlık görüntüsü kanıtında yer alan iki gerçek yerel makine NRPT GUID değeri `{REDACTED-NRPT-GUID-1}` ve `{REDACTED-NRPT-GUID-2}` olarak maskelendi. (Raporda kalan `{20C4FEBA-1E87-46D0-9474-970520EE7689}` değeri makineye özel olmayıp `NativeNrpt.cs` içindeki sabit `OwnedSubKeyName` uygulama anahtarıdır.)
2. **Özel VPN / Tailnet İzi Temizliği:** Yorum, rapor ve test senaryolarındaki `.ts.net` ve `100.100.100.100` örnekleri genel kurumsal test değerleriyle (`.vpn.internal`, `10.200.0.1`) değiştirildi.
3. **Önbellek ve Otomatik Yayın Koruması:** Yerel diskte kalan eski Python önbellek dizini (`tools/__pycache__`) temizlendi ve `tools/test/verify-release.ps1` içindeki `kisisel bilgi SIZMIYOR` kapısına yerel dizin kalıpları ile maskelenen GUID parçaları kalıcı denetim kuralı olarak eklendi.

---

## 3. Faz B — Kaynak Kod Güvenlik ve Dayanıklılık Sertleştirmeleri

`src/adblock/*.cs`, `src/terminal/Terminal.cs` ve `build-terminal.cmd` üzerinde yapılan satır satır güvenlik denetiminde tespit edilip kapatılan uç durumlar:

| Bileşen | Tespit Edilen Uç Durum / Risk | Uygulanan Kalıcı Mühendislik Çözümü |
|---|---|---|
| **`DnsUpstream.cs`** (`DnsWireSecurity`) | Üst sunucudan dönen DNS yanıtlarında yalnızca başlık ve soru bölümü (`[0..questionEnd)`) doğrulanıyor; yanıt gövdesindeki (`ANCOUNT + NSCOUNT + ARCOUNT`) bozuk RR uzunlukları veya sıkıştırma işaretçisi döngüleri (`0xC0 0x0C`) denetlenmiyordu. | Kesik olmayan (`TC=0`) tüm üst sunucu yanıtlarına **`ValidateResourceRecordFraming`** ve **`TrySkipWireDomainName`** eklendi. Yalnızca geriye dönük işaretçilere (`12 <= target < cur`) ve en fazla `16` sıçramaya izin verilerek kendine işaret, ileri işaretçi ve çok halkalı döngüler matematiksel olarak imkânsız hale getirildi; `0x40`/`0x80` ayrılmış etiket bitleri, `>255` oktet isimler ve paket sınırını aşan `RDLENGTH` değerleri reddedildi. |
| **`DnsUpstream.cs`** (`DohConnectionPool`) | **Soak Testinde Yakalanan Çoklu Bayat Soket Hatası:** Sunucu veya NAT, havuzda bekleyen birden fazla sıcak TLS soketini aynı anda kapattığında (TLS `close_notify` nedeniyle `Socket.Available > 0` göründüğünde), `attempt == 0` hatası sonrası çalışan `retryFresh` (`attempt == 1`) adımı yeniden `TryPopWarm` çağırıp havuzdan ikinci bir ölü soket çekerek `SERVFAIL` döndürebiliyordu. | `attempt == 1` (`retryFresh`) adımında havuzdan soket çekilmesi devre dışı bırakıldı (`(attempt == 0) ? TryPopWarm(...) : null`); bayat bağlantı hatası sonrasında **her zaman doğrudan taze TLS 1.2 bağlantısı (`ConnectNewTlsAsync`)** kurulması garanti edildi. Yoğun sekme açılışları için uç başına havuz kapasitesi `MaxIdlePerEndpoint = 12`, `MaxConcurrentPerEndpoint = 16` olarak dengelendi. |
| **`DnsUpstream.cs`** (`Refresh` & HTTP Ayrıştırıcı) | Uyku/uyanma (`WM_POWERBROADCAST`) ve ağ geçişlerinde `Refresh()` uç listesini güncelliyor ancak `_dohPool` içindeki bayat TLS soketlerini kapatmıyordu; ayrıca HTTP parça okuyucusunda `totalBody + chunkSize` toplamı `chunkSize = 0x7FFFFFFF` gönderildiğinde işaretli 32-bit taşmasına uğrayabiliyordu. | `DohConnectionPool.ClearIdleConnections()` eklendi ve `SystemDnsUpstream.Refresh()` başında çağrılarak ağ/uyku geçişlerinde tüm bayat soketlerin anında tahliyesi sağlandı. HTTP ayrıştırıcısında RFC 7230 §3.3.3 gereği hem `Transfer-Encoding` hem `Content-Length` taşıyan çelişkili yanıtlar ile farklı tekrarlı `Content-Length` başlıkları reddedildi; parça sınırı taşmasız `chunkSize > maxAllowed - totalBody` biçimine alındı. |
| **`DnsUpstream.cs`** (`ForwardUdpAsync`) | **Soak Testinde Yakalanan WinNAT Efemer Port Çakışması:** Windows 10/11 üzerinde Hyper-V / WSL / WinNAT dışlanan efemer UDP port aralıklarına (`50000–52051`) otomatik bağlanma denk geldiğinde `Socket.Connect` `WSAEINVAL` / `WSAEACCES` fırlatabiliyordu. | `ForwardUdpAsync` içine `AccessDenied` / `InvalidArgument` / `AddressAlreadyInUse` hatalarına karşı 3 denemeli anlık yeni efemer UDP soket kurtarması eklendi. |
| **`DnsSink.cs`** | `DnsSink.Dispose()` çağrıldığında dinleyici soketler kapanıyor ancak kabul edilmiş ve yavaş okuma bekleyen yerel TCP istemci soketleri `1500 ms` zaman aşımı dolana dek açık kalabiliyordu. | `_stopCts` (`CancellationTokenSource`) tüm yerel TCP okuma/yazma zamanlayıcılarına bağlandı; `Dispose()` çağrıldığı anda bekleyen yavaş TCP istemcileri `< 5 ms` içinde derhal sonlandırılıyor. `EvaluateQuery` içine ek tampon uzunluğu (`n <= data.Length`, `qnameBuf.Length >= 256`) korumaları eklendi. |
| **`BlocklistManager.cs`** | Otel/kafe Wi-Fi giriş ekranları (Captive Portal) `HTTP 200 OK` ile HTML yorumu (`<!--`), `<script>`, `<meta>`, `# yorum` arkasına gizlenmiş `<html>` veya JSON dizisi (`[...]`) döndürdüğünde erken aşamada yakalanması gerekiyordu. | `HttpBlocklistFetcher.Download` içine `Content-Type` (`text/html`, `application/xhtml`, `application/json`) reddi; `ValidateRawTextFile` içine ise baştaki `<`, `{`, `[` karakterleri ile ilk 4 KiB örneklemde gömülü `<!doctype`, `<html`, `<script` taraması eklendi. Başarısız indirmede çalışan `adblock.txt` ve `allowlist.txt` dosyalarına dokunulmaz. |
| **`Terminal.cs` & `build-terminal.cmd`** | Kullanıcı etkileşimli konsolda `1` veya `2` tuşuna basılı tuttuğunda geçiş süresi boyunca konsol girdi tamponunda biriken tuş tekrarları ardışık aç/kapat tetikleyebiliyordu; çok daraltılmış eski konsollarda satır kırpma sınırı taşabiliyordu. | Etkileşimli kipte `Toggle` tamamlanır tamamlanmaz `DrainBufferedInteractiveKeys()` (`Console.KeyAvailable`) ile birikmiş tuş tekrarı fırtınası temizlendi (yönlendirilmiş stdin testlerini etkilemez). `RenderLegacyConsoleColor` dar pencere sınırları güvenli hale getirildi; `build-terminal.cmd` içine `/warn:3` ve kilitli çalışan `.exe` için güvenli `.old.exe` dönüşümü eklendi. |

---

## 4. Faz C — Deterministik Fuzzing ve 13 Dakikalık İzole Soak Testi

### 4.1 Deterministik DNS Tel Formatı ve Kural Fuzzing Paketi (`TestPhase2.cs` Bölüm 16)

Sabit tohumla (`Seed = 0xE70DF4`) tamamen tekrarlanabilir olarak `tools/adblock/test-adblock.cmd` içine entegre edilen fuzzing vektörleri:

| Fuzzing Kategorisi | Vektör Sayısı | Kapsanan Saldırı / Bozulma Sınıfları | Sonuç |
|---|---|---|---|
| **Canlı UDP `DnsSink` Soket Fuzzing** | **4.500** | `0..16` bayt kesik başlıklar, `0xC0 0x0C` kendine işaret döngüsü, iki halkalı işaretçi döngüsü, `>63` bayt etiketler (`64..191`), `>253` karakter QNAME (`300` bayt), `QDCOUNT=0` / `0xFFFF`, kesik etiketler, `0x40`/`0x80` ayrılmış etiket bitleri, etiket içi `NUL`/kontrol/nokta baytları, `QR=1` yanıt paketleri, bit-flip mutasyonları ve `4.200` bayta kadar rastgele PRNG yükleri (her 900 pakette bir canlı doğruluk yoklamalı). | **`PASS`** (`0` çökme, ardından gelen sorgu `1 ms` içinde çözüldü) |
| **Canlı TCP `DnsSink` Çerçeve Fuzzing** | **550** | 1 baytlık yarım uzunluk öneki gönderip kapatma, `300` bayt önek bildirip `9` baytta kesme, `0x0000` ve `0xFFFF` aşırı büyük çerçeve önekleri, bozuk/rastgele TCP DNS çerçeveleri. | **`PASS`** (`0` çökme, sıfır soket sızıntısı) |
| **Üst Sunucu DNS Yanıtı (`DnsWireSecurity`) Fuzzing** | **600** | RR sahibi alanında kendi ofsetine (`target == cur`) ve ileri ofsete (`target > cur`) işaret eden sıkıştırma döngüleri, paket boyutunu aşan `RDLENGTH=200`, `5` baytlık kesik RR başlığı, eksik kayıtlı `ANCOUNT=4` (`TC=0`) ve rastgele bozulmuş RR kuyrukları. | **`PASS`** (Bozuk RR çerçevelerinin tamamı reddedildi) |
| **Captive Portal ve Karışık Liste Fuzzing** | **219** | `9` farklı `HTTP 200 OK` Captive Portal/ikili/kesik yanıt türü + UTF-8 BOM, karışık `CR`/`LF`/`CRLF` satır sonları, sonda nokta, `0.0.0.0` hosts, `*.wildcard`, `>63` etiket ve `>253` alan adı sınır girdileri. | **`PASS`** (`adblock.txt` ve `allowlist.txt` bayt bayt korundu) |
| **Toplam Deterministik Tel Formatı + Liste Vektörü** | **5.869** *(5.650 DNS tel formatı + 219 liste)* | | **`%100 PASS`** |

---

### 4.2 13 Dakikalık (`780` sn) Kesintisiz İzole Soak ve Sızıntı Testi (`tools/adblock/soak-adblock.cmd`)

- **Test Yapılandırması:** Yönetici yetkisi gerektirmeyen izole loopback kipi; **HaGeZi Multi PRO** ölçeğinde **`243.334` engelleme + `2` izin kuralı** (`178,6 ms` yükleme süresi); yerel gerçek TLS 1.2 (`SslStream`) HTTP/1.1 Keep-Alive DoH üst sunucusu (`2 ms` hızlı ve `18 ms` gecikmeli dalgalar, `Content-Length` ve `Transfer-Encoding: chunked` dönüşümlü); **`56` eşzamanlı istemci iş parçacığı** (`A`, `AAAA`, `HTTPS Tip 65`, UDP + TCP karışık sorgular + `%8` canlı bozuk fuzz paketi enjeksiyonu); her 4 dalgada bir sessiz bekleme aralığı + **sunucu tarafı tüm Keep-Alive TLS bağlantılarının aniden kapatılması (`DropActiveConnections`)** + ani 56 istemcili sorgu patlaması; çalışma sırasında **`27` canlı `243k` kural yenilemesi (`ReloadRules`)** ve **`16` tam `Stop()/Start()` döngüsü**.

#### Dakika Dakika Soak Testi Ölçüm Tablosu (`0 .. 13` Dakika)

| Dakika | Kümülatif Geçerli Sorgu | Hata | WorkingSet64 (MiB) | Private (MiB) | Canlı GC (MiB) | OS Handle | Thread | Genel Gecikme `p50 / p95 / p99` (ms) | Yerel Engel `p50 / p99` (ms) | Keep-Alive DoH `p50 / p99` (ms) |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **0** | 0 | **0** | 106,74 | 100,91 | 11,78 | 1.724 | 161 | — | — | — |
| **1** | 36.444 | **0** | 122,33 | 115,37 | 51,63 | 1.759 | 165 | `0,59 / 94,22 / 125,40` | `0,150 / 4,762` | `49,32 / 127,39` |
| **2** *(Isınma Bazı)* | 72.077 | **0** | 142,32 | 134,89 | 21,94 | 1.740 | 160 | `0,65 / 94,84 / 125,62` | `0,167 / 5,221` | `48,96 / 138,86` |
| **3** | 108.008 | **0** | 164,15 | 156,64 | 56,04 | 1.782 | 163 | `0,67 / 93,99 / 124,84` | `0,161 / 5,512` | `48,34 / 126,04` |
| **4** | 143.323 | **0** | 126,67 | 118,97 | 39,97 | 1.762 | 159 | `0,67 / 94,34 / 125,48` | `0,172 / 5,301` | `55,70 / 138,26` |
| **5** | 180.084 | **0** | 155,91 | 148,05 | 23,00 | 1.751 | 158 | `0,55 / 94,24 / 125,64` | `0,150 / 4,855` | `49,84 / 137,06` |
| **6** | 216.221 | **0** | 124,60 | 117,34 | 20,39 | 1.816 | 166 | `0,57 / 94,33 / 125,35` | `0,152 / 4,391` | `50,33 / 127,49` |
| **7** | 252.264 | **0** | 148,81 | 141,38 | 21,63 | 1.858 | 167 | `0,58 / 94,20 / 125,32` | `0,152 / 4,033` | `49,17 / 126,46` |
| **8** | 288.605 | **0** | 162,30 | 154,60 | 23,56 | 1.791 | 158 | `0,65 / 94,23 / 125,35` | `0,157 / 5,862` | `56,72 / 137,05` |
| **9** | 324.332 | **0** | 140,68 | 132,98 | 24,67 | 1.793 | 160 | `0,66 / 94,29 / 125,48` | `0,153 / 5,257` | `51,16 / 127,37` |
| **10** | 357.602 | **0** | 101,59 | 93,75 | 25,10 | 1.813 | 164 | `0,63 / 94,45 / 125,44` | `0,144 / 5,535` | `58,22 / 128,24` |
| **11** | 393.739 | **0** | 129,14 | 121,31 | 52,77 | 1.816 | 163 | `0,56 / 94,06 / 125,01` | `0,144 / 5,167` | `49,30 / 126,02` |
| **12** | 429.373 | **0** | 140,68 | 132,67 | 19,60 | 1.782 | 157 | `0,63 / 94,11 / 125,63` | `0,168 / 5,019` | `49,33 / 126,68` |
| **13** *(Bitiş)* | **465.714** | **0** | **113,06** | **104,95** | **24,80** | **1.780** | **156** | **`0,66 / 94,63 / 125,67`** | **`0,156 / 5,804`** | **`49,74 / 138,88`** |

#### Soak Sızıntı Analizi Özeti (`Dk 2` Isınma Bazı → `Dk 13` Bitiş)

- **İşlenen Toplam Paket:** **`508.032`** (`296.425` engellenen `NXDOMAIN` + `169.289` şifreli Keep-Alive DoH yanıtı + `42.318` canlı bozuk fuzz paketi).
- **Toplam Sorgu Hatası:** **`0`** (`%0,0000` hata oranı).
- **Bağlantı Yeniden Kullanımı ve Canlı Geçişler:** `169.289` DoH sorgusu (sunucu tarafı periyodik tüm bağlantıları koparma testleri dahil) yalnızca `5.594` TLS el sıkışmasıyla (**`%96,7` Keep-Alive yeniden kullanım oranı**) tamamlandı; `27` tam `243k` kural hot-reload ve `16` `Stop/Start` döngüsü kesintisiz geçti.
- **Kalıcı Yönetilen GC Belleği:** `15,21 MiB` → `17,67 MiB` (**`+2,46 MiB`**, `27` adet `~10 MiB` kural tablosu değişiminin tamamı doğal GC ile geri kazanıldı).
- **İşletim Sistemi `WorkingSet64`:** `142,32 MiB` → `113,06 MiB` (**`-29,26 MiB`**, doğrusal eğim **`-2,54 MiB/dk`** — bellek sızıntısı yok).
- **İşletim Sistemi Tanıtıcıları (`HandleCount`):** `1.740` → `1.780` (`Dk 6`'da `1.816`, `Dk 13`'te `1.780`; yarı milyon pakette net fark yalnızca **`+40`**, doğrusal sızıntı yok).
- **İş Parçacığı Sayısı (`ThreadCount`):** `160` → `156` (**`-4` iş parçacığı**, doğrusal eğim **`-0,23 thread/dk`** — iş parçacığı sızıntısı yok).

---

## 5. Faz D — Yayın Paketleme ve Doğrulama Kapıları

### 5.1 Yayın Paketi (`tools/make-release.ps1` → `release/etodpx-v2.4.zip`)

`tools/make-release.ps1` ve `tools/test/verify-release.ps1` güncellenerek dağıtım paketinin hem klasik WPF arayüzünü hem yeni monokrom terminali ve DNS AdBlocker başlangıç şablonlarını tek klasörde eksiksiz üretmesi sağlandı (`11` dosya):

1. `etodpx.exe` (WPF arayüzü, `2.4.0.0`, simge gömülü)
2. `etodpx.exe.config`
3. `etodpx-tune.exe` (Strateji bulucu, `2.4.0.0`)
4. `etodpx-terminal.exe` (Minimal monokrom terminal + DNS AdBlocker + çökme bekçisi, `2.4.0.0`, simge gömülü)
5. `WinDivert.dll`
6. `WinDivert64.sys`
7. `etodpx.conf` (Depo kökündeki güvenli şablon; makineye özel `bin\etodpx.conf` sızmaz)
8. `hosts.txt` (Depo kökündeki temiz şablon)
9. `adblock.txt` (Depo kökündeki **24 kurallık MIT başlangıç listesi**; indirilen `4,66 MiB` GPL-3.0 HaGeZi listesi pakete veya git deposuna sızmaz)
10. `allowlist.txt` (Depo kökündeki temiz izin listesi şablonu)
11. `OKU.txt` (WPF arayüzü, `etodpx-terminal.exe` ve `--guncelle` kullanım kılavuzu)

### 5.2 Doğrulama Kapıları Sonuç Tablosu

| # | Doğrulama Kapısı | Komut | Sonuç | Kanıt / Özet |
|---|---|---|---|---|
| **1** | WPF Ana Uygulama Derlemesi | `build.cmd` | **`PASS`** | `bin\etodpx.exe` sıfır hata/uyarı |
| **2** | Strateji Bulucu Derlemesi | `tools\tune\build-tune.cmd` | **`PASS`** | `bin\etodpx-tune.exe` sıfır hata/uyarı |
| **3** | Monokrom Terminal & AdBlocker Derlemesi | `build-terminal.cmd` | **`PASS`** | `bin\etodpx-terminal.exe` (`/warn:3`, simge + `2.4.0.0`) |
| **4** | Çekirdek Öz Test Paketi | `tools\selftest\build-selftest.cmd` | **`PASS`** | **`213 / 213`** (`kalan: 0`) |
| **5** | AdBlock Regresyon + 5.650 Vektör Fuzzing | `tools\adblock\test-adblock.cmd` | **`PASS`** | **`250 / 250`** (`58` Faz 0 + `10` İlke + `168` Faz 2–4 + `14` Güvenilirlik) |
| **6** | 13 Dakikalık İzole Soak ve Sızıntı Testi | `tools\adblock\soak-adblock.cmd` | **`PASS`** | **`465.714`** sorgu + **`42.318`** fuzz paketi, **`0` hata**, sıfır sızıntı |
| **7** | Ön-Uçuş ve Canlı HaGeZi Multi PRO İndirme | `tools\adblock\verify-live-win11.ps1 -AllowNonAdminPreFlight` | **`PASS`** | `242.633` kural (`4,66 MiB`, `69,96 MiB` izole WorkingSet), kök MIT liste korundu |
| **8** | Sıfırdan Klon ve Yayın Paketi Denetimi | `tools\test\verify-release.ps1` | **`PASS`** | **`32 / 32`** (`0` uyarı, `0` hata, `11` dosyalık temiz `.zip` doğrulandı) |
| **9** | Korunan Çekirdek Dosyalar & Süreç Temizliği | `git diff` + `git status` + süreç kontrolü | **`PASS`** | Korunan dosyalarda `0` bayt fark, açık arka plan test süreci = `0` |
