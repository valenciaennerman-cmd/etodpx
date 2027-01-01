# EtoDPX Next — Faz 0

**1 Ocak 2027 · Windows 11 x64 · Başlangıç sürümü `565e1d5`**

## Kapsam kararı

Mevcut EtoDPX DPI motoru korunacak. Yeni terminalde DPI ve DNS tabanlı reklam ve takipçi engelleme birbirinden bağımsız açılıp kapanacak. WireGuard, VPN tüneli, harici sunucu kurma veya kiralama ve VPN profili yönetimi kapsamdan çıkarıldı. Uygulama IP adresini gizlemez.

İlk sürümde iki anahtar, arka plana alma, kısa hata bildirimleri ve çıkış yeterli. Telemetri, sorgu günlüğü, performans paneli, yeni servis ve otomatik liste indirme yok.

**Karar** — İzole prototip çalışıyor. Gerçek Windows DNS ilkelerinin uygulanması ve kaldırılması sanal makinede doğrulanana kadar genel kullanıma hazır sayılmıyor.

## Uygulanan tasarım

- **Terminal.** `build-terminal.cmd` Windows ile gelen C# derleyicisiyle ayrı bir `bin\etodpx-terminal.exe` üretir. WPF giriş noktası, mevcut `etodpx.cmd` ve `src/engine` kaynakları korunur. Normal kip WPF ile aynı tek örnek kilidini kullanır. Her iki özellik de başlangıçta kapalıdır.
- **DPI.** Terminal mevcut `DpiEngine` sınıfını ve mevcut ayarları kullanır. Yalnızca DPI açıldığında WinDivert gerekir. AdBlocker, DPI paket yoluna kod eklemez ve `hosts.txt` dosyasını kullanmaz.
- **DNS.** Windows'un [ad çözümleme ilkeleri (NRPT)](https://learn.microsoft.com/windows-server/networking/dns/name-resolution-policy-table) ile yalnızca engel kapsamındaki tam adlar ve son ekler yerel yanıtlayıcıya yönlendirilir. İzin verilen alt alanlar için daha özel muafiyet planlanır. Diğer sorgular olağan Windows çözümleyicisinde kalır. Yeni bir DNS sağlayıcısı seçilmez. Mevcut şifreleme ayarları değiştirilmez.
- **Yerel yanıtlayıcı.** Gerçek kipte yalnızca `127.0.0.1:53` üzerinde UDP ve TCP dinler. A ve AAAA dahil engellenen sorgulara NXDOMAIN döner. Yanlışlıkla gönderilen liste dışı sorgulara REFUSED verir. Dışarıya sorgu iletmez. Bu nedenle testlerde harici veya sahte bir üst DNS sunucusu gerekmez.
- **Liste.** `adblock.txt` 24 alan adı içeren elle hazırlanmış başlangıç listesidir. İlk derlemede `bin` altına kopyalanır. Kişisel düzenlemeler sonraki derlemelerde korunur. `ads.example` kendi alt alanlarını da kapsar, `!static.ads.example` bu dalı serbest bırakır. İzin önceliklidir. Uluslararası adlar ASCII Punycode biçiminde yazılır. Üst sınır 256 farklı kural ve 128 KB. Geçersiz liste etkinleştirilmez.
- **Kaynaklar.** Kapalıyken DNS soketi yoktur. Açıkken iki iş parçacığı soketlerde bekler. PowerShell, Windows ilkelerini denetlerken veya değiştirirken kısa süreli çalışır. Ek DNS hizmeti, NuGet paketi ve sürücü kurulumu gerekmez.

## DNS ayarlarının korunması

1. Adaptörlerin DHCP, statik IPv4/IPv6, DoH ve rota ayarlarına yazılmaz. WPF uygulamasının eski DNS onarım yedekleri ayrı kalır.
2. Liste doğrulanır ve iki yerel soket açılır. Port çakışırsa kurallara geçilmez. Başka bir yerel veya etkin NRPT ilkesi varsa açılış reddedilir.
3. [Yerel kurallara](https://learn.microsoft.com/en-us/powershell/module/dnsclient/add-dnsclientnrptrule) EtoDPX etiketi ve alan adı/sunucu özet değeri yazılır. Kalıcı kural aynı zamanda geri alma kaydıdır. Yazılan ve etkin ilkeler yeniden okunur. Başarısızlıkta geri alma denenir. Geçişler Windows DNS önbelleğini temizler.
4. Kapatma, dinleyici hatası veya normal çıkışta, yalnızca sahiplik işareti ve içeriği doğrulanan kurallar kaldırılır. Elle değiştirilen ad veya sunucu korunur. Geri alma başarısız olursa terminal uyarır ve yeniden denemeye izin verir.
5. Zorla sonlandırma veya elektrik kesintisinde temizleme gecikebilir. Sonraki normal yönetici açılışı kalan kuralları denetler. Tek başına temizlemek için WPF ve terminal kapalıyken yönetici olarak `bin\etodpx-terminal.exe --geri-al` çalıştırılır. İzole kip hiçbir gerçek kuralı okumaz veya değiştirmez.

## Deneme ve ölçüm

Komut isteminde, depo kökünde çalıştırılır.

```bat
tools\adblock\test-adblock.cmd
bin\etodpx-terminal.exe --izole
```

**1** DPI, **2** AdBlocker, **B** bildirim alanına geçiş, **Q** çıkış. Bildirim alanında simgeye sağ tıklayarak iki özellik yönetilebilir. İzole kipte DPI ve Windows ilkeleri taklit edilir. Gerçek DNS yanıtlayıcısı geçici bir yerel port kullanır.

| Denetim | Sonuç | Kapsam |
|---|---|---|
| Mevcut öz test | 213/213 geçti | Mevcut WinDivert kitaplığıyla çevrimdışı kontroller |
| Yeni C# paketi | 58/58 geçti | Dört anahtar durumu, UDP/TCP, IPv4/IPv6 loopback, A/AAAA, izin ve son ek, hatalı girdi, port çakışması, kısmi işlem, yeniden deneme, PowerShell iletişimi |
| Sahte Windows ilkeleri | 10/10 geçti | İzin ve engel ayrımı, yarım yazma, etkinleşmeme, açılışta kurtarma, yabancı ve elle değiştirilmiş kurallar |
| Temiz klasörde terminal | Geçti | WinDivert dosyaları bulunmayan kaynak kopyasında derleme ve 68 yeni kontrol |
| Gerçek Windows ilkeleri, canlı DPI, tepsi ve ağ | Bekliyor | Bu aşamada sürücü başlatılmadı, sistem DNS ayarları değiştirilmedi |

İzole terminalde DPI kapalı, AdBlocker açık ve sorgu yokken tek bir 5 saniyelik ölçümde çalışma kümesi 21,8 MiB, özel bellek 18,3 MiB ve süreç işlemci süresi farkı 0 ms ölçüldü. Bu değerler kısa bir boşta ölçümdür. Gerçek trafik, açılış sırasındaki PowerShell ve arka plan menüsü ayrıca ölçülmeli.

## Faz 1 için kalan doğrulamalar

- İzole Windows 11 sanal makinesinde başlangıç ilkelerini, etkin DNS sunucularını ve DHCP/statik ayarlarını kaydet. Sentetik adlarla gerçek tam ad, son ek, muafiyet ve liste dışı çözümlemeyi denetle. Kapatınca başlangıç durumuyla karşılaştır.
- Terminali zorla sonlandır, yeniden açmayı ve tek başına geri almayı dene. Başka uygulamanın ilkesi, değiştirilmiş kural, dolu port, ağ geçişi ve tepsiden çıkış senaryolarını doğrula.
- DPI ve AdBlocker'ın dört durumunu gerçek motorla karşılaştır. Sorgu yükünde gecikme, CPU ve bellek ölç. Canlı test atlanırsa raporda ayrı göster.
- Tarayıcıların bağımsız şifreli DNS kullanımı filtreyi atlayabilir. DNS, içerikle aynı alan adından sunulan reklamları güvenilir biçimde ayıramaz. YouTube reklamlarının tamamı için engelleme garantisi yoktur.
