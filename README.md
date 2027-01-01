# etodpx

Windows için DPI atlatma aracı. GoodbyeDPI ve zapret ile aynı işi yapar, ama
tek bir tasarım hedefi var: **ping'e ve hıza dokunmamak.**

Arayüzde günlük kullanım için tek bir büyük düğme var. Bir site açılmazsa
aynı penceredeki **Discord / Roblox açılmıyor mu? Tek tıkla düzelt** düğmesi bağlantıya
ayarı kendi bulur. Koruma başlatılırken bir hata oluşursa bu düğme duruma göre
**Sorunu düzelt ve tekrar dene** seçeneğine dönüşür.

## Yeni terminal ve DNS AdBlocker (deneysel)

Mevcut pencere ve DPI motoru korunuyor. Alternatif Türkçe terminali yönetici izni,
sürücü kurulumu veya Windows DNS değişikliği olmadan denemek için komut isteminde çalıştır.

```bat
build-terminal.cmd
bin\etodpx-terminal.exe --izole
```

**1** DPI'ı, **2** AdBlocker'ı açıp kapatır. **B** denetimi bildirim alanındaki
simgenin sağ tık menüsüne taşır. **Q** veya menüden **Çıkış** iki işlevi durdurur.
Terminalde başlangıçta ikisi de kapalıdır. İzole kipte DPI ve Windows DNS ilkeleri
taklit edilir. Yalnızca yerel DNS yanıtlayıcısı geçici bir portta çalışır.

**Canlı Windows 11 kabul testi ana makinede geçti** (1 Ocak 2027, sanal makine
değil): 102.147 kural, 43,37 MiB çalışma kümesi, `taskkill /F` sonrası 12 ms'de
kural temizliği ve DPI × AdBlocker `00/10/01/11` durumları. Oturum kapatma, uyku
dönüşü ve ağ değişimi yalnızca benzetimle sınandı. Ayrıntı:
[Faz 3 canlı test raporu](PHASE3_LIVE_REPORT.md).

Parametresiz `bin\etodpx-terminal.exe` yönetici izni ister ve WPF sürümüyle aynı
anda çalışmaz. WinDivert yalnızca DPI için gerekir. AdBlocker açıldığında tek bir
geçici kök Windows DNS ilkesi (NRPT, `.` → `127.0.0.1`) eklenir; bütün sistem DNS
sorguları yerel yanıtlayıcıya gelir. Listedeki adlar NXDOMAIN alır, diğerleri üst
DNS sunucusuna iletilir. Adaptör DNS ayarları ve `hosts` dosyası değişmez.
Geçişlerde Windows DNS önbelleği temizlenir. Başka bir yazılımın kök (`.`) ilkesi,
etkin Grup İlkesi DNS kuralı veya dolu 53 numaralı port varsa AdBlocker açılmaz;
Tailscale gibi alan adına özel ilkeler korunur. Tarayıcının kendi DNS hizmeti
filtreyi atlayabilir.

`bin\adblock.txt` her açma işleminde okunur. Her satıra bir alan adı yaz.
Alt alanlar da kapsanır. Örneğin `ads.example` engelinden `!izinli.ads.example`
satırıyla bir dalı hariç tutabilirsin. İzin önceliklidir. Kişisel izinler için bin\allowlist.txt kullanılır; sınır 1.000.000 kural
ve 64 MB'tır. Kullanıcı kontrolünde atomik liste güncellemesi için
`bin\etodpx-terminal.exe --guncelle` çalıştırılabilir (varsayılan olarak **HaGeZi Multi PRO** indirilir; isteğe bağlı `--guncelle light`, `--guncelle pro`, `--guncelle ultimate` kademeleri veya özel `https://...` adresi verilebilir). Derleme mevcut listeyi korur. DPI'ın `hosts.txt` dosyası ayrıdır.

Normal çıkışta yalnızca EtoDPX'in işaretlediği ve doğruladığı kurallar kaldırılır.
Zorla kapatmada `--koruyucu` bekçisi ve geçici (`REG_OPTION_VOLATILE`) NRPT anahtarı kuralları otomatik temizler. WPF ve terminal
kapalıyken yalnızca geri alma için `bin\etodpx-terminal.exe --geri-al` çalıştır.
Bu komut eski **Tek tıkla düzelt** yedeklerini kullanmaz.

[Faz 0 raporu](ETODPX_NEXT_PHASE0.md) ilk prototipi, [Faz 2 raporu](PHASE2_REPORT.md) güncel mimariyi, ölçümleri ve bilinen sınırları açıklar.
İzole paketi tek başına çalıştırmak için `tools\adblock\test-adblock.cmd` kullan.

---

## Hızlı başlangıç

```bat
etodpx.cmd
```

Bu kadar. Betik gerekirse derler, WinDivert eksikse indirir, sonra uygulamayı
yönetici olarak açar. Aç, düğmeye bas, siteyi dene.

**DNS'ini şimdiden değiştirme.** Gerekip gerekmediğini araç sana söyleyecek.

Desteklenen sistem **64 bit Windows 10/11**'dir. Güncel Windows 10/11 ile gelen
.NET Framework 4.8 dışında .NET SDK, Visual Studio veya Node gerekmez. Derleyici
(`csc.exe`) Windows'la birlikte gelir.

### Hangi dosyayı ne zaman çalıştıracaksın

Depoda derlenmiş `.exe` yok — kaynak kodu var, ilk çalıştırmada kendisi
derleniyor. Karışmasın diye:

| Dosya | Ne yapar | Ne zaman |
|---|---|---|
| **`etodpx.cmd`** | Gerekirse derler, WinDivert eksikse indirir, uygulamayı açar | **Normalde sadece buna çift tıkla.** Tek ihtiyacın olan bu. |
| `build.cmd` | Yalnızca derler, hiçbir şey açmaz | Kaynak kodu değiştirdiysen |
| `tools\setup-windivert.cmd` | Sürücüyü indirir | `etodpx.cmd` zaten çağırıyor; elle kurmak istersen |
| `bin\etodpx-tune.exe` | Arayüzün kullandığı otomatik ölçüm aracı | Normal kullanıcı bunu elle açmaz |
| `tools\test\test-all.cmd` | Dört test paketini sırayla çalıştırır | Kod değiştirdiysen, göndermeden önce |

Yani sıradan bir kullanıcı için tek adım var:

```bat
etodpx.cmd
```

İlk çalıştırma birkaç saniye sürer (derleme + sürücü indirme), sonrakiler anında
açılır. Uygulama yönetici izni ister — WinDivert bir çekirdek sürücüsü, onsuz
paket yakalanamaz.


### Site hâlâ açılmıyorsa

Ana penceredeki **Discord / Roblox açılmıyor mu? Tek tıkla düzelt** düğmesine bas. Uygulama
önce sürücüyü, sonra DNS'i, ardından TLS/SNI engelini ve bağlantı stratejisini
sırayla ölçer. DNS bozuksa aktif internet adaptörünün mevcut ayarını yedekleyip
Cloudflare, Google ve Quad9 şifreli DNS'lerini sırayla dener; her birini Discord
ve Roblox'un uygulamada kullandığı gerçek uçlarla doğrular ve düz DNS'e sessizce
düşmez. Hiçbiri çalışmazsa eski
ayarı geri yükler ve tekrar döngüsü yerine ağ ayarları seçeneğini gösterir. Çalışan stratejiyi
`etodpx.conf` dosyasına yazar ve korumayı yeniden açar. Komut istemi açmak,
klasör adresi yazmak veya uygulamayı yeniden başlatmak gerekmez.

Ölçüm önce engelin cinsini bulur:

| Ne diyorsa | Ne yapacaksın |
|---|---|
| `zaten aciliyor` | Bir şey yapma, o sitede engel yok |
| `DNS ZEHIRLI` | Bir şey yapma; uygulama üç şifreli DNS sağlayıcısını sırayla dener |
| `SNI engeli` | Hiçbir şey; uygulama stratejileri dener ve doğrusunu uygular |
| `IP seviyesinde engel` | etodpx bunu aşamaz, VPN gerekir |
| `alan adi cozulemiyor` | Yazım hatası |

> **Önemli:** Depodaki `fake_ttl_value = 4` yalnızca örnek başlangıç değeridir.
> Sahte TCP paketi varsayılan olarak kapalıdır; bu değer ancak `fake_ttl = true`
> yapıldığında kullanılır. Doğru değer operatöre ve hatta göre değişir — onu
> güvenle bulan araç `etodpx-tune.exe`'dir.

### Ayarı başka cihaza taşıma — çalışmaz

`bin\etodpx.conf` dosyasını kopyalayıp başka bir makinede kullanmak **işe
yaramaz**, aynı evdeki başka bir bilgisayarda bile. Sebebi `fake_ttl_value`:
bu sayı, sahte paketin DPI kutusuna ulaşması için kaç hop yaşayacağını söyler
ve makineden makineye değişir.

En sık karşılaşılan hali: **sanal makine.** NAT arkasındaki bir VM'de trafik
önce sanal ağ geçidine gider, yani ana makineye göre **bir hop fazladır**. Ana
makinede DPI 4. hop'taysa VM'de 5. hop'tadır; `fake_ttl_value = 4` ile sahte
paket DPI'a hiç ulaşmaz ve hiçbir şey atlatılmaz. Uygulama "KORUMA AÇIK" der
ama site açılmaz.

Wi-Fi ile kablolu bağlantı arasında geçmek, modem değiştirmek, farklı ISS —
hepsi aynı sonucu verir.

**Doğrusu:** her yeni cihazda ana penceredeki **Otomatik düzelt** düğmesini bir
kez çalıştır.

Klasörü paylaşırken `bin\etodpx.conf` dosyasını **hiç koyma** — uygulama ilk
açılışta güvenli şablondan kendisi üretir.

### DNS ne zaman gerekir?

Sadece ISS'in o alan adı için sahte adres döndürüyorsa. Türkiye'de bazı siteler
DNS'ten, bazıları SNI'dan engelli — ikisi ayrı şeyler. Örneğin bu satırların
yazıldığı hatta `discord.com` DNS'ten de SNI'dan da engelliyken `x.com` sadece
SNI'dan engelliydi. etodpx paketleri parçalar; DNS seni baştan yanlış sunucuya
yollarsa yapabileceği bir şey yoktur. Kendin bakmak istersen:

```bat
nslookup discord.com
nslookup discord.com 1.1.1.1
```

İki cevap tamamen farklıysa DNS'in zehirli.

**Türkiye'de büyük ihtimalle gerekecek.** Test ettiğim hatta ISS'in DNS
sunucuları `discord.com` için engel sayfasını (`195.175.254.2`) döndürüyor.
Elle ayarlanan `1.1.1.1 / 1.0.0.1` kaldırılıp otomatiğe dönüldüğünde Discord
tekrar açılmaz hale geldi — yani DHCP ile gelen çözümleyici zehirli.

Yine de bunu peşinen yapma: ana penceredeki **Tek tıkla düzelt** akışı DNS'i
sistem çözümleyicisiyle bağımsız DoH kaynaklarına karşı ölçüyor. Gerekirse aktif
adaptöre Cloudflare, Google ve Quad9 DoH seçeneklerini sırayla ve şifreleme zorunlu
olarak deniyor; değişiklikten önce
`etodpx-dns-backup-<adaptör>.conf` dosyasına geri alma noktası yazıyor.

---

## Ping ve hız neden etkilenmiyor

Bu tür araçların çoğu 80/443 üzerindeki **bütün** paketleri kullanıcı alanına
çeker, inceler ve geri enjekte eder. Her paket için kernel↔userspace gidiş
dönüşü demek bu — indirme sırasında saniyede on binlerce kez.

etodpx bunu yapmaz. Filtre WinDivert sürücüsünün içinde, çekirdekte değerlendirilir
ve yalnızca şunları geçirir:

| Yakalanan | Yakalanmayan |
|---|---|
| TLS ClientHello (443, ilk paket) | Tüm TCP veri paketleri |
| HTTP istek satırı (80, ilk paket) | ICMP / ping |
| QUIC Initial (UDP 443, ilk paket) | Oyun trafiği, UDP |
| | İndirme, yükleme, video akışı |
| | Yerel ağ, modem arayüzü, loopback |

Yani bir bağlantı başına **bir** paket işlenir; gerisi çekirdeği hiç terk etmez.
Bir sayfa açarken bu 20–50 paket eder. Aktarımın kendisi sıfır ek yük görür,
`ping` çıktısı hiç değişmez.

Motor tarafında da gecikme oynamasın diye:

- Paket yolunda **hiç bellek tahsisi yok** — bütün tamponlar açılışta alınır,
  böylece çöp toplayıcı duraklaması paket işlemeye karışmaz.
- Paket iş parçacıkları `Highest` öncelikte ve neredeyse hep bloke bekliyor;
  sürecin tamamı normal öncelikte kalır, böylece tam ekran bir oyunla
  işlemci yarışına girmez.
- Sürücü kuyruğu tavana ayarlı (16384 paket / 32 MB) — ani yoğunlukta
  paket düşmez.
- Filtre önce ucuz alanlara bakar (yön, protokol, port), payload kontrolü en sonda.

---

## Nasıl çalışıyor

Engelleme, DPI kutusunun TLS ClientHello içindeki alan adını (SNI) ya da HTTP
`Host:` başlığını okumasıyla oluyor. etodpx bunu üç katmanda bozuyor:

**1. Sahte paket (decoy).** Gerçek veriden hemen önce, aynı sıra numarasıyla
zararsız bir alan adı taşıyan sahte bir ClientHello gönderilir. DPI ilk gördüğü
bunu işler. Sahte paket sunucuya asla ulaşmaz:

- *düşük TTL* ile gider — DPI kutusunu geçer ama sunucuya varmadan yolda ölür;
- *bozuk TCP checksum* ile gider — checksum doğrulamayan DPI paketi yutar,
  sunucunun TCP yığını atar;
- *pencere dışı sıra numarası* ile gider — sunucu "eski veri" deyip atar.

Üçü de aynı işi farklı yoldan yapar ve **hangisinin çalıştığı hatta göre
değişir**. Test ettiğim Türk Telekom hattında yalnızca TTL yöntemi işe yaradı;
diğer ikisi hiçbir şey açmadı. Bu yüzden `etodpx-tune.exe` var — doğru olanı
tahminle değil ölçerek buluyor.

**2. Bölme (split).** Gerçek istek, tam olarak alan adının ana etiketinin
ortasından ikiye ayrılır — `you|tube.com` gibi. Hiçbir pakette imzanın tamamı
bulunmaz.

**3. Ters sıra (disorder).** İkinci parça önce gönderilir. Akışı düzgün
birleştirmeyen DPI'lar alan adını hiç göremez. Sunucunun TCP yığını ise
sıra dışı segmentleri zaten normal şekilde toparlar — bu standart TCP davranışı,
kayıp veya yeniden gönderim üretmez.

QUIC (HTTP/3) tarafında da aynı mantık: sahte bir Initial paketi düşük TTL ile
önden gider, gerçeği arkasından. QUIC kapatılmadığı için Google/YouTube hızı
olduğu gibi kalır.

### Protokol tanıma neden yapısal doğrulanıyor

Bir paketi "bu TLS ClientHello" ya da "bu QUIC Initial" diye tanımak için birkaç
bayta bakmak yetmez. Şifreli bir akışın ortasındaki rastgele veri, kısa desenlere
tesadüfen uyar: `16 03 .. .. .. 01` deseni **16 milyonda bir** tutar, ki 100 GB'lık
bir indirmede birkaç kez gerçekleşir. Yanlış tanınan pakete geçerli checksum'lı
sahte paket enjekte edilir ve TTL fazla yüksekse bu sunucuya ulaşıp veriyi bozar.

Bu yüzden üç protokolde de yapı doğrulanır:

| Protokol | Ek doğrulama |
|---|---|
| TLS | Kayıt uzunluğu ile el sıkışma uzunluğu tutarlı olmalı |
| HTTP | İstek satırı gerçekten ` HTTP/1.x` ile bitmeli |
| QUIC | Sürüm alanı (v1/v2) ve bağlantı kimliği uzunluğu geçerli olmalı |

Öz test bunu 20.000 rastgele paketle sınıyor: eski gevşek kontrolü geçen
paketlerin tamamı eleniyor, gerçek olanlar geçmeye devam ediyor.

### Oyun oynuyorsan

etodpx oyun trafiğine dokunmaz, ama iki noktaya dikkat edildi:

- **UDP/443'te QUIC olmayan trafik.** Steam Datagram Relay (CS2 ve diğer Valve
  oyunları) kısıtlı ağlarda oyun trafiğini UDP/443 üzerine düşürebilir. Sadece
  paketin ilk baytına bakmak yetmez — o aralık rastgele bir baytın %6'sına denk
  gelir ve oyun paketi yanlışlıkla QUIC sanılıp araya sahte paket girebilir.
  Bu yüzden QUIC **sürüm alanı** ve bağlantı kimliği uzunluğu da doğrulanır.
- **Süreç önceliği.** `high_priority` varsayılan olarak **kapalı**. Paket iş
  parçacıkları zaten `Highest` önceliğinde ve neredeyse hep bloke bekliyor;
  sürecin tamamını yükseltmek arayüzü de yükseltir ve tam ekran bir oyunla
  işlemci yarışına sokar.

Yine de tedirginsen `quic = off` yap — QUIC yolunu tamamen kapatır, TLS/HTTP
atlatma çalışmaya devam eder.

---

## Ayarlar

Arayüzde ayar yok; hepsi `bin\etodpx.conf` içinde. Değiştirdikten sonra
etodpx'i yeniden başlat.

| Anahtar | Varsayılan | Ne yapar |
|---|---|---|
| `tls` | `disorder` | TLS için kip: `fake+disorder`, `fake+split`, `fake`, `disorder`, `split`, `off` |
| `http` | `disorder` | HTTP için aynı seçenekler |
| `quic` | `fake` | `fake` (hızı korur), `drop` (TCP'ye düşürür, en uyumlu), `off` |
| `split_pos` | `host` | `host`, `midsld` veya sabit bayt sayısı |
| `fake_ttl` | `false` | Sahte TCP paketini düşük TTL ile yolla; önce ayarlayıcıyla ölçülmeli |
| `fake_ttl_value` | `4` | **Hatta göre değişir** — `etodpx-tune.exe` ile bul |
| `fake_ttl_value_v6` | `0` | IPv6 için ayrı hop-limit (`0` = `fake_ttl_value` ile aynı) |
| `fake_badsum` | `false` | Sahteyi bozuk checksum ile yolla |
| `fake_wrongseq` | `false` | Sahteyi pencere dışı sıra numarasıyla yolla |
| `http_host_case` | `false` | HTTP `Host:` başlığını RFC uyumlu `hOSt:` biçimine dönüştürür |
| `hostlist` | `hosts.txt` | Yalnızca bu dosyadaki adlara dokunulur — aşağıya bak |
| `skip_private` | `true` | Yerel ağ hedeflerine hiç dokunma |
| `high_priority` | `false` | Süreç önceliğini yükseltir — oyun oynarken kapalı kalsın |
| `threads` | `0` | 0 = otomatik |
| `auto_start` | `true` | Uygulama açılınca korumayı başlat |

### Hangi siteler kapsamda — `hosts.txt`

Desync **yalnızca** `bin\hosts.txt` içindeki adlara uygulanır. Kutudan çıktığı
gibi Discord ve Roblox var:

```
discord.com
discordapp.com
discord.gg
roblox.com
```

Eşleşme nokta sınırında son ektir: `roblox.com` satırı `www.roblox.com`,
`apis.roblox.com`, `gamejoin.roblox.com` gibi bütün alt adları da kapsar —
alt adlar için ayrı satır yazmana gerek yok. `notroblox.com` eşleşmez.

Başka bir engelli site için pencerenin sağ üstündeki **`+`** düğmesini (veya tepsi simgesi menüsündeki **Engelli site ekle…** seçeneğini) kullanabilir ya da adını doğrudan `bin\hosts.txt` alt satırına yazabilirsin; dosya değiştiğinde yeniden başlatmaya gerek kalmadan **canlı yüklenir**. İstersen tek bir alan adına özel strateji de tanımlayabilirsin (ör. `x.com fake+disorder ttl=5 midsld`).
Ama **önce ölç, sonra ekle**: engelli olmayan bir adı listeye koymak yalnızca
zarar verir. DPI kutusu bölünmüş paketi düşürünce Windows yeniden gönderir ve
bağlantı TCP zaman aşımı merdivenini tırmanır — oyun içinde 30 saniyelik donma
buradan gelir.

Roblox'un CDN'i (`rbxcdn.com`) bu yüzden listede **yok**: ölçüldü, engelli
değil. Avatarlar ve resimler zaten doğrudan yükleniyor; listeye eklemek onları
bozardı. Bir adın gerçekten engelli olup olmadığını şöyle görürsün:

```bat
bin\etodpx-tune.exe t0.rbxcdn.com
```

`zaten aciliyor` diyorsa listeye ekleme.

> Sürüm yükseltirken `build.cmd`, kendi eklediğin satırları korur. v2.3'ten ilk
> v2.4 derlemesine geçerken `roblox.com` varsayılanını mevcut `bin\hosts.txt`
> dosyasına bir kez ekler; bundan sonraki kişisel düzenlemelerin üzerine yazmaz.

### Bir site açılmıyorsa: tahmin etme, ölçtür

DPI kutuları operatöre, şehre, hatta abonelik tipine göre farklı davranır.
Evrensel doğru ayar yok — sadece **senin hattında** çalışan ayar var. Onu bulan
bir araç var:

```bat
bin\etodpx-tune.exe acilmayansite.com
```

Buraya **açılmayan sitenin gerçek adresini** yaz — `discord.com`, `x.com` gibi.
Hiç adres vermezsen `discord.com`, `cdn.discordapp.com`, `x.com` ve `roblox.com`
üzerinden ölçer.

Araç önce engelin cinsini teşhis eder:

| Teşhis | Anlamı |
|---|---|
| `alan adi cozulemiyor` | Yazım hatası ya da DNS engeli — etodpx'in konusu değil |
| `IP seviyesinde engel` | TCP bağlantısı bile kurulmuyor, etodpx aşamaz |
| `zaten aciliyor` | Burada engel yok |
| `SNI engeli` | **etodpx bunu aşabilir** — tarama başlar |

Sadece son durumda 31 stratejiyi tek tek dener. Her biriyle gerçek TLS el
sıkışması yapar (sertifika doğrulaması **açık** — engel sayfası başarı
sayılmaz), sıralamayı gösterir ve kazananı `etodpx.conf` dosyasına yazar.
Çalışan etodpx varsa ölçüm için durdurur; bitince yeniden başlat.

Süreyi belirleyen şey **çalışmayan** stratejiler: başarısız bir el sıkışması
zaman aşımına kadar (~4 sn) sürer, başarılı olan anında biter. Tarama bu yüzden
üç yerden kısaltılıyor:

- **Ölçüye yalnızca aşılabilir hedefler girer.** Zaten açılan bir hedef her
  stratejide başarılı olup puanı sabit şişirir. IP seviyesinde engelli olan ise
  hiçbirinde açılmaz — tam puan asla yakalanamayacağı için erken çıkış hiç
  devreye girmez ve 31 stratejinin tamamı boşuna taranır.
- **Kazananı geçemeyeceği anlaşılan strateji kesilir.** Kalan denemelerin hepsi
  geçse bile en iyi puan aşılamıyorsa devam etmek sonucu değiştirmez.
- **Tarama hedef başına tek deneme yapar; kazanan tam derinlikte doğrulanır.**
  Tek şanslı bir el sıkışması yanlış ayar yazdırmasın diye. Doğrulamayı
  geçemeyen aday elenir ve tarama kaldığı yerden sürer.

Gerçek bir ölçümde (Türk Telekom hattı, 4 hedef, kazanan 20. sırada bulundu) bu
üçü birlikte el sıkışma sayısını **252'den 54'e** indirdi: `x.com` o hatta zaten
açık olduğu için ölçüye girmedi, taranan 31 stratejinin 18'i ikinci başarısız
denemede kesildi, kazanan ise tam derinlikte 9/9 doğrulandı.

Gerçek bir çıktı (Türk Telekom hattı, hedef discord.com):

```
temel durum (koruma yok)   0/3
badsum / wrongseq / bölme  0/3   <- hiçbiri yetmiyor
ttl 1..3                   0/3   <- sahte paket DPI'a varmadan ölüyor
ttl 4..7                   3/3   <- DPI kutusu 4. hop'ta
```

Bu hatta DPI 4. hop'ta, sunucu 8. hop'ta. `fake_ttl_value = 4` sahte paketi
DPI'a ulaştırıp sunucudan önce öldürüyor. Değer **işe yarayan en düşük** olmalı:
ne kadar düşükse sunucuya ulaşıp bağlantı bozma riski o kadar az.

### Manuel denemek istersen

1. `fake_ttl_value` değerini 3 → 5 → 7 diye artır (8 ve üstü genelde riskli).
2. `quic = drop` yap. Site HTTP/3 üzerinden takılıyorsa bu çözer.
3. `split_pos = midsld` ya da `1` dene.
4. `fake_badsum = true` dene — bazı hatlarda TTL yerine bu tutar.

---

## Dosya düzeni

```
etodpx/
  etodpx.cmd              tek tıkla derle + kur + çalıştır
  build.cmd              yalnızca derler
  etodpx.conf             varsayılan ayarlar (şablon)
  assets/etodpx.ico       uygulama simgesi
  src/
    Program.cs           giriş noktası, yönetici kontrolü, tek örnek kilidi
    Config.cs            ayar dosyası okuyucu
    engine/
      WinDivert.cs       sürücü interop katmanı
      Engine.cs          filtre kurulumu, iş parçacıkları, yaşam döngüsü
      Desync.cs          stratejiler (sıcak yol, tahsissiz)
      Hostname.cs        SNI ve HTTP Host konumlandırma
      Fakes.cs           sahte ClientHello / HTTP / QUIC üretimi
      Packet.cs          IP/TCP/UDP başlık işlemleri
      Stats.cs           sayaçlar
    ui/                  pencere, tema, güç düğmesi, tepsi simgesi
  tools/
    setup-windivert.cmd  sürücüyü indirir
    make_icon.py         uygulama simgesini üretir
    localize.py          kaynakları UTF-8 BOM ile normalize eder
    tune/                otomatik strateji bulucu
    test/                77 kontrollük ağ test paketi
    selftest/            öz test (yönetici gerekmez)
    uipreview/           arayüz önizleme + ekran görüntüsü aracı
  bin/                   çıktı — tamamen üretilir, depoya girmez
```

`bin/` klasörü `.gitignore` içinde. Derlenmiş dosyalar, WinDivert sürücüsü ve
**test günlükleri** oraya yazılır; günlükler hangi siteleri denediğini içerdiği
için depoya konmamalı.

Simgeyi değiştirmek istersen altı hazır stil var:

```bat
python tools\make_icon.py --list
python tools\make_icon.py --preview 256
python tools\make_icon.py --style C
```

---

## Doğrulama

Dört ayrı test paketi var. Hepsini birden çalıştırmak için:

```bat
tools\test\test-all.cmd
```

| Paket | Kontrol | Yönetici | Ne yapar |
|---|---|---|---|
| Öz test | 213 | hayır | Motor mantığı, DNS sağlayıcı geçişi, ayar doğrulama, ayrıştırıcılar, filtre söz dizimi |
| İzole AdBlocker | 231 | hayır | Yerel DNS, geçici NRPT, çökme bekçisi, DoH havuzu, terminal ve geri alma |
| Yayın denetimi | 29 | hayır | Temiz klonu sıfırdan derler, sürüm/platform uyuşmazlığı ve sızıntı arar |
| Ağ paketi | 77 | etodpx açık olmalı | Gerçek bağlantılar, ping, hız, yan hasar |

**Yayın denetimi** GitHub'a atmadan önce en önemlisi: git'in gerçekten takip
edeceği dosyaları boş bir klasöre kopyalar ve orada sıfırdan derler. "Bende
çalışıyordu" hatalarını yakalar — depoya girmemiş bir kaynak, sabit kodlanmış
yol, eksik simge. Ayrıca günlük dosyası, derlenmiş ikili veya kişisel bilgi
sızıp sızmadığına bakar.

```bat
powershell -File tools\test\verify-release.ps1
```

### Öz test

Yönetici gerekmez:

```bat
tools\selftest\build-selftest.cmd
```

213 kontrol yapar: WinDivert interop yapısının bayt boyutunu ve bit
konumlarını doğrular (yanlış olsa sürücü belleği sessizce bozardı), filtre söz
dizimini **gerçek WinDivert kütüphanesine** derletir, sahte ClientHello'yu kendi
ayrıştırıcısına okutur, SNI ve Host ayrıştırıcılarını kırpılmış ve bozuk verilere
karşı sınar, IPv4/IPv6 paket yolunu ve bölme aritmetiğini doğrular, SYN/RST ve
akış-ortası verinin es geçildiğini kanıtlar.

Bu sürüm çalışır durumda ölçüldü:

| Ölçüm | etodpx kapalı | etodpx açık |
|---|---|---|
| ping 1.1.1.1 paket kaybı | 0/12 | 0/20 |
| ping ortalama | 9 ms | 8 ms |
| 3 site HTTPS (toplam) | 3611 ms | 3375 ms |
| 16 site TLS el sıkışması | discord.com engelli | **16/16 başarılı** |
| discord.com (0/3 → ) | 0/3 | 3/3 |

16 site testi **tam sertifika doğrulamasıyla** yapıldı: sertifika adı ve zinciri
kontrol edildi, yani engel sayfası ya da araya giren bir sunucu başarı
sayılmadı. Listede Discord'un dört ucu, x.com, Google, YouTube, GitHub,
Instagram, Steam, Reddit ve Outlook vardı; hepsi geçti. Ping ortalaması ve
kayıp oranı değişmedi.

### Kapsamlı test paketi

etodpx **açıkken** çalıştır — 77 kontrol, yönetici gerekmez:

```bat
tools\test\test.cmd
```

Neyi ölçtüğü:

| Bölüm | Kontrol | Ne bakar |
|---|---|---|
| A | 6 | Süreç, sürücü, ayar dosyası, bellek, iş parçacığı |
| B | 10 | Ping kaybı/ortalama/jitter, ağ geçidi, 1400 bayt, MTU, Discord IP |
| C | 20 | Genel sitelerde TLS el sıkışması |
| D | 8 | Discord uçları |
| D2 | 10 | Roblox uçları + engelsiz `rbxcdn.com` yan hasar kontrolü |
| E | 5 | HTTP port 80, Discord API, güncelleme ucu |
| F | 11 | DNS, localhost, yerel ağ, 443/80 dışı portlar, UDP, IPv6 |
| G | 1 | İndirme hızı |
| H | 6 | 40 ardışık + 10 eşzamanlı el sıkışma, CPU, kararlılık |

Bütün TLS testleri **tam sertifika doğrulamasıyla** yapılır — engel sayfası
başarı sayılmaz. İçlerinde bir de negatif test var: `expired.badssl.com`
bilerek reddedilmeli, edilmiyorsa doğrulama çalışmıyor demektir.

Sonuç `bin\etodpx-test.log` dosyasına da yazılır.

### Arayüzü tasarımla oynarken görmek için (yönetici gerekmez):

```bat
powershell -File tools\uipreview\shoot.ps1 -State on
```

---

## Sorun giderme

**Site hâlâ engel sayfasına gidiyor** — ana koruma motoru DNS'e dokunmaz; ancak
**Tek tıkla düzelt** akışı zehirlenme ölçerse aktif bağlantıya geri alınabilir
şifreli DNS kurabilir. ISS DNS'i sahte IP döndürüyorsa yalnızca paket parçalamak
yetmez (belirtisi: sertifika adı uyuşmazlığı hatası).

```bat
nslookup discord.com
nslookup discord.com 1.1.1.1
```

Uygulama en düşük metrikli gerçek internet rotasını seçer; VPN/tünel açıkken
fiziksel adaptörü körlemesine tercih etmez. Bir DoH sağlayıcısı doğrulanamazsa
ilk ayara dönüp sıradakini dener. Üçü de başarısızsa eski DNS listesini geri
yükler, durumu **KORUMA SINIRLI** olarak gösterir ve aynı testi yinelemek yerine
**Ağ ayarlarını aç** seçeneğini sunar. Ayrıntılar `etodpx-repair.log` içindedir.

**"WinDivert servisi devre dışı bırakılmış"** — makinede eski bir WinDivert
servisi kayıtlı ve başlatma tipi *Devre Dışı* yapılmış. Genelde daha önce
kurulmuş bir GoodbyeDPI / zapret / ByeDPI kalıntısı ya da antivirüs
müdahalesidir. Yönetici komut isteminde:

```bat
sc stop WinDivert
sc delete WinDivert
```

Sonra etodpx'i yeniden aç — WinDivert servisi kendini sıfırdan kurar.

**"Yönetici izni gerekiyor"** — WinDivert bir çekirdek sürücüsü, yönetici
olmadan yüklenemez. `bin\etodpx.exe` zaten yönetici isteyecek şekilde
imzalanmış manifest taşıyor; UAC penceresini onayla.

**"Windows bilgisayarınızı korudu"** — UAC manifesti bir kod imzası değildir.
Dağıtılan EXE için güvenilir bir kod imzalama sertifikası kullanılmadıkça
SmartScreen ilk çalıştırmada uyarı gösterebilir. Sertifika hazır olduğunda paket
`powershell -File tools\make-release.ps1 -SigningThumbprint <parmak-izi>` ile
imzalı üretilebilir; betik iki EXE'yi de zaman damgalayıp imzayı doğrular.

**"Sürücü Windows tarafından engellendi"** — Windows Güvenliği → Cihaz
güvenliği → Çekirdek yalıtımı → *Bellek bütünlüğü* açıksa WinDivert
yüklenmeyebilir.

**Antivirüs uyarısı** — WinDivert paket yakalama sürücüsü olduğu için bazı
antivirüsler onu "hacktool" diye etiketler. GoodbyeDPI, zapret ve benzeri
bütün araçlar aynı sürücüyü kullanır.

**Koruma birden durduysa** — motor kendi kendine durursa (sürücü hatası, güvenlik
yazılımı müdahalesi) pencere hatayı gösterir, tepsideyken de baloncuk uyarısı
çıkar. Ayrıca `bin\etodpx-fault.log` dosyasına zaman damgalı olarak yazılır.
Dosya yoksa hiç arıza olmamış demektir — sorunu başka yerde aramak lazım.

**Bir şey bozulduysa** — sürücü uygulama kapanınca kaldırılır. Tek tıkla düzelt
şifreli DNS'i başarıyla kurduysa bu ayar Discord'un çalışmaya devam etmesi için
kalıcıdır; önceki sunucular uygulama klasöründeki
`etodpx-dns-backup-<adaptör>.conf` dosyasında saklanır. Başarısız kurulumlarda
uygulama bu yedeği kendisi geri yükler. Hosts dosyasına dokunulmaz.

---

## Notlar

- WinDivert (LGPLv3 / GPLv2) ayrı bir projedir, etodpx onu yalnızca kullanır.
  `tools\setup-windivert.cmd`, dosyayı `github.com/basil00/WinDivert` resmi
  sürüm sayfasından indirir ve SHA256 özetini ekrana yazar — GitHub'daki
  değerle karşılaştırabilirsin.
- Sürücünün Authenticode imzası geçerli, ancak imzalayan Microsoft değil;
  WinDivert 2.2.2 sürümü üçüncü taraf bir sertifikayla imzalanmış (Chengdu
  Misi Ting Technology). Bu, upstream'in yayımladığı resmi ikilinin kendisidir —
  GoodbyeDPI ve zapret de aynı dosyayı kullanır. Bilerek kurmuş ol.
- etodpx trafiği şifrelemez ve yeniden yönlendirmez. VPN değildir; sadece
  gönderdiğin paketleri DPI'ın okuyamayacağı şekilde parçalar.
