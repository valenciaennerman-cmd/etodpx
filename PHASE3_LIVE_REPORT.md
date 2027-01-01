# EtoDPX Next — Faz 3 Canlı Windows 11 Kabul Testi Raporu

**Tarih:** 2027-01-01 18:21:43 +03:00  
**Genel Durum:** `PASS` *(Tüm Ön-Uçuş ve 6 Canlı Kabul Kapısı Yönetici Windows 11 ortamında doğrulandı)*

## 1. Canlı Ölçüm Özeti

| Metrik | Ölçülen Değer |
|---|---|
| **İndirilen HaGeZi Multi LIGHT Kural Sayısı** | **102.147** (`2,00 MiB`, `863 ms`) |
| **Windows 11 `Dnscache` Etkin NRPT Algılama Süresi** | **310 ms** |
| **Canlı ~102k Kural Bellek Tüketimi (`WorkingSet64` / `Private`)** | **43,37 MiB / 34,8 MiB** |
| **Canlı `HKLM` Üzerinde `taskkill /F` Bekçi Kurtarma Süresi** | **12 ms** |

## 2. Kapı Bazlı Doğrulama Tablosu

| Kapı | Kontrol | Durum | Kanıt / Ayrıntı |
|---|---|---|---|
| **ÖN-UÇUŞ** | Özyineleme (DNS Loop) Kontrolü | **`PASS`** | DnsUpstream.cs ve DnsSink.cs içinde sistem DNS çözümleyicisi çağrısı = 0 |
| **ÖN-UÇUŞ** | Güncelleme Kilit Yalıtımı | **`PASS`** | DnsSink kural okuması Interlocked (kilitsiz); --guncelle tek-örnek kilidinden ve DnsSink sorgu yolundan bağımsız |
| **ÖN-UÇUŞ** | MIT vs GPL-3.0 Depo Hijyeni | **`PASS`** | İndirilen GPL-3.0 liste bin\ altında tutuluyor ve çalışma zamanı liste/günlük dosyaları .gitignore korumalı |
| **ÖN-UÇUŞ** | Korunan Dosya Bütünlüğü | **`PASS`** | src/engine, src/ui, etodpx.conf, Config.cs, Program.cs git diff = 0 bayt |
| **KAPI 1** | Canlı HTTPS HaGeZi Multi LIGHT İndirme | **`PASS`** | 102147 kural (2 MiB) 863 ms içinde indirildi |
| **KAPI 1** | adblock-meta.conf Kayıt Doğrulaması | **`PASS`** | Kaynak=https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/light-onlydomains.txt / Sürüm=2027.0101.0752.01 / Lisans=https://github.com/hagezi/dns-blocklists/blob/main/LICENSE |
| **KAPI 1** | Depo Kökü 24 Kurallık MIT adblock.txt Koruması | **`PASS`** | Kök adblock.txt değişmedi (24 kural, SHA-256=8be50ccb0459cef1...) |
| **KAPI 1** | Canlı Test Reklam Alan Adları HaGeZi Kapsam Doğrulaması | **`PASS`** | bin\adblock.txt içinde doğrulandı: static.doubleclick.net, pagead2.googlesyndication.com |
| **KAPI 0** | Başlangıç HKLM NRPT ve Ağ Anlık Görüntüsü | **`PASS`** | Mevcut NRPT alt anahtar sayısı = 2 ({REDACTED-NRPT-GUID-1}, {REDACTED-NRPT-GUID-2}); Etkin ilke = 67 |
| **KAPI 0** | 90 Saniyelik Bağımsız Ölü Adam Sigortası | **`PASS`** | Bağımsız sigorta süreci aktif (PID=33104); süre her başarılı kontrolde yenilenir |
| **KAPI 2** | Windows 11 Dnscache Get-DnsClientNrptPolicy -Effective Algılaması | **`PASS`** | '.' -> 127.0.0.1 etkin=True (Algılama=310 ms, Anahtar={20C4FEBA-1E87-46D0-9474-970520EE7689}) |
| **KAPI 2** | Doğrudan 127.0.0.1:53 DnsSink Soket Doğrulaması | **`PASS`** | static.doubleclick.net RCODE=3, pagead2.googlesyndication.com RCODE=3 (3=NXDOMAIN), github.com RCODE=0 (ANCOUNT=1) |
| **KAPI 2** | Sistem Düzeyi Engelleme (static.doubleclick.net) | **`PASS`** | DnsQuery_W=9003 (9003=NXDOMAIN), Resolve-DnsName engellendi=True, Dns.GetHostAddresses engellendi=True |
| **KAPI 2** | Sistem Düzeyi Engelleme (pagead2.googlesyndication.com) | **`PASS`** | DnsQuery_W=9003 (9003=NXDOMAIN), Resolve-DnsName engellendi=True, Dns.GetHostAddresses engellendi=True |
| **KAPI 2** | Sistem Düzeyi İzinli A + AAAA Çözümlemesi (cloudflare.com) | **`PASS`** | A=104.16.133.229, AAAA=2606:4700::6810:84e5 |
| **KAPI 2** | Sistem Düzeyi İzinli A + AAAA Çözümlemesi (google.com) | **`PASS`** | A=172.217.23.142, AAAA=2a00:1450:4017:823::200e |
| **KAPI 2** | Yalnızca IPv4 Alan Adı: A Kaydı + Temiz AAAA NODATA (github.com) | **`PASS`** | A=140.82.121.3, AAAA=NODATA, DnsQuery_W(AAAA)=9501 (9501=NODATA), Dns.GetHostAddresses adres sayısı=1 |
| **KAPI 2** | Canlı HTTPS Bağlantısı (https://github.com) | **`PASS`** | HTTPS 200 OK (deneme 1) |
| **KAPI 2** | Canlı Süreç Bellek Ölçümü (~102k HaGeZi) | **`PASS`** | WorkingSet64 = 43.37 MiB / PrivateMemorySize64 = 34.8 MiB (PID=34236) |
| **KAPI 3** | taskkill Öncesi Canlı --koruyucu Bekçisi | **`PASS`** | Ana PID=34236, bekçi sayısı=1, Guardian PID=22096, canlı=True |
| **KAPI 3** | taskkill /F Sonrası --koruyucu Canlı HKLM NRPT Temizliği | **`PASS`** | taskkill başarılı=True, HKLM NRPT anahtarı silindi=True (12 ms), bekçi çıkış kodu=0x00000000, etkin tablodan kalktı=True |
| **KAPI 3** | taskkill /F Hemen Sonrası Normal Sistem DNS ve HTTPS | **`PASS`** | github.com -> 140.82.121.4 / HTTPS 200 OK (deneme 1) |
| **KAPI 3** | Bekçi Sürecinin Kendiliğinden Kapanması | **`PASS`** | Kalan etodpx-terminal süreci = 0 |
| **KAPI 4** | Durum 00 (DPI KAPALI / AdBlocker KAPALI) | **`PASS`** | DPI=KAPALI, AdBlocker=KAPALI, github.com=140.82.121.4 |
| **KAPI 4** | Durum 10 (DPI AÇIK / AdBlocker KAPALI) | **`PASS`** | DPI=AÇIK, AdBlocker=KAPALI, github.com=140.82.121.3, HTTPS 200 OK (deneme 1) |
| **KAPI 4** | Durum 01 (DPI KAPALI / AdBlocker AÇIK) | **`PASS`** | DPI=KAPALI, AdBlocker=AÇIK, static.doubleclick.net=9003 (9003=NXDOMAIN), HTTPS 200 OK (deneme 1) |
| **KAPI 4** | Durum 11 (DPI AÇIK / AdBlocker AÇIK) | **`PASS`** | DPI=AÇIK, AdBlocker=AÇIK, pagead2.googlesyndication.com=9003 (9003=NXDOMAIN), cloudflare.com A=104.16.132.229, google.com AAAA=2a00:1450:4017:822::200e, HTTPS 200 OK (deneme 1) |
| **KAPI 4** | Bağımsız Tekil Kapatma (11->10) | **`PASS`** | DPI=AÇIK, AdBlocker=KAPALI, HTTPS 200 OK (deneme 1) |
| **KAPI 4** | Bağımsız Tekil Kapatma (11->01) | **`PASS`** | DPI=KAPALI, AdBlocker=AÇIK, static.doubleclick.net=9003 (9003=NXDOMAIN) |
| **KAPI 5** | Normal Terminal Çıkışı (Q) | **`PASS`** | Çıkış kodu = 0 |
| **KAPI 5** | HKLM NRPT Başlangıç Anlık Görüntüsü Eşleşmesi | **`PASS`** | Yetim EtoDPX anahtarı = 0, etkin tablo temiz=True, başlangıç=[{REDACTED-NRPT-GUID-1}, {REDACTED-NRPT-GUID-2}], bitiş=[{REDACTED-NRPT-GUID-1}, {REDACTED-NRPT-GUID-2}], değerler aynı=True |
| **KAPI 5** | Adaptör DNS ve etc\hosts Değişmezlik Kanıtı | **`PASS`** | Adaptör IPv4/IPv6 DNS adresleri aynı=True, hosts SHA-256 aynı=True |
| **KAPI 5** | Asılı Süreç / Bekçi Kontrolü | **`PASS`** | Kalan etodpx-terminal / --koruyucu süreci = 0 (bilgi: WinDivert servisi başlangıç=yok, bitiş=Running) |
| **KAPI 5** | Korunan Kaynak Dosyalar Bitiş git diff Kontrolü | **`PASS`** | git diff = 0 bayt |
