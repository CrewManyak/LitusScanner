# LitusScanner 3.0

Minecraft SS (screenshare) aracı. C# + WPF, tek EXE, Windows 10/11 üzerinde ek kurulum istemez.
Yalnızca okur: hiçbir dosyayı silmez veya değiştirmez (tarayıcı veritabanları için geçici kopya açıp siler).
Rapor bilgisayardan dışarı gönderilmez.

EXE imzasızdır: Akıllı Uygulama Denetimi açık bilgisayarda çalışmaz.

## SS akışı

1. Yönetici olarak aç, oyuncu adını yaz (isteğe bağlı: özel dizeler).
2. Mod seç, başlat. Oyuncunun onayı ekranda alınır.
3. **Bulgular**: her kayıtta "Ne demek / Nasıl doğrulanır / Yanlış alarm olabilir mi" rehberi var. Doğruladıklarını işaretle.
4. **SS araçları** ile elle kontrol et. Her tablonun üstünde neye bakılacağı yazar.
5. **Yetkili kararı**: karar, not, kontrol listesi → Discord özeti, HTML rapor veya kanıt paketi (ZIP).

En iyi sonuç için tarama sırasında Minecraft açık olmalı.

## Modlar

| Mod | İçerik |
|---|---|
| Hızlı | Bypass kontrolleri, process, enjeksiyon, Java belleği, tarayıcı geçmişi, Prefetch/BAM/UserAssist, silinen dosyalar, kullanıcı klasörleri, modlar, makrolar, hesap adları, ortam, loglar |
| Derin | Hızlı + tüm diskler, jar/exe/ayar içerikleri, Windows servis belleği, System32 imzaları, hard link, başlangıç kayıtları, Defender, USB |
| Ayrıntılı | Derin + orijinal `HileKiran.ps1` motoru (EXE içine gömülü) |

## Yüzde nasıl hesaplanır

En güçlü tespitin puanı temel alınır; başka alanlardaki izler ve bypass uyarıları küçük eklemeler yapar.
Kesin kanıt yoksa 84'ü geçmez, hiçbir durumda 100 olmaz. Kalemleri raporda listelenir.
Bu kural tabanlı bir göstergedir, ölçülmüş bir olasılık değildir.

## Sınırlar

- Kernel seviyesindeki ve donanımla (DMA) çalışan hileler görülemeyebilir.
- Fare belleğine kayıtlı makrolar görülemez.
- Hesap listesinde yalnızca Minecraft oyuncu adları okunur; e-posta ve oturum anahtarı alınmaz.

## Hile ismi eklemek

- Tarama anında: "Özel dizeler" alanı veya "Dize arama" aracı.
- Kalıcı (derlemeden): EXE'nin yanına `imzalar_ek.txt`, her satıra bir isim.
- Kaynaktan: `motor\HileKiran.ps1` listelerini düzenleyip yeniden derle.

## Derleme

    powershell -ExecutionPolicy Bypass -File build.ps1

Çıktı: `dist\LitusScanner.exe`.

## Ağ

"Online mod doğrulama" açıkken mod dosyalarının yalnızca SHA1 özeti Modrinth/Megabase'e sorulur.
"VirusTotal" düğmesi yalnızca SHA256 özetini tarayıcıda açar.
