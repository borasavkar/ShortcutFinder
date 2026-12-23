<p align="center">
  <img src="Assets/icon.png" width="112" height="112" alt="Shortcut Finder Icon" />
</p>

<h1 align="center">Shortcut Finder — Kısayol Bulucu ve Onarıcı</h1>

<p align="center">
  <b>Bozuk Windows kısayollarını (.lnk) bulan, diğer sürücülerdeki yeni konumlarını akıllıca tahmin eden ve tek tıkla onaran masaüstü aracı.</b><br/>
  <i>A clean Windows desktop utility that finds broken shortcuts (.lnk), automatically predicts moved targets across drives, and repairs them in one click.</i>
</p>

---

## 🇹🇷 Özellikler

- **Akıllı Sürücü ve Klasör Tahmini:** Örneğin eski kısayollarınız `F:\Oyunlar\...` yoluna gidiyorsa ve dosyalarınız artık `E:\Oyunlar\...` (veya `E:\Arsiv\Oyunlar\...`) sürücüsündeyse, tarama sırasında diğer tüm takılı sürücüleri otomatik kontrol eder ve yeni hedefi hiçbir ek işlem gerektirmeden önerir.
- **Tek Tıkla Toplu Onarım:** Tahmin edilen veya eşleşen tüm kısayolların hedef yolunu, başlama klasörünü (*Start in*) ve özel ikon yolunu tek tıkla günceller.
- **Sanal ve Sistem Kısayolu Koruması:** Denetim Masası, UWP uygulamaları ve geçerli Windows Installer (MSI) kısayollarını yanlışlıkla bozuk olarak işaretlemez.
- **Klasörde Otomatik Hedef Bulucu:** Klasör adı tamamen değişmiş dosyaları seçtiğiniz disk veya klasörde adına ve üst klasör benzerliğine göre arayıp bulur.
- **Toplu Yol Değiştirme:** Sık rastlanan bozuk yol öneklerini tek tıkla seçip eski/yeni yol dönüşümü yapmanızı sağlar.
- **Güvenli Silme & Tam Geri Alma (Undo):** Gereksiz kısayolları doğrudan silmek yerine **Geri Dönüşüm Kutusu'na** taşır; yapılan onarımları orijinal baytlarına kadar geri alabilir.

### İndirme ve Çalıştırma

1. [**Releases**](https://github.com/borasavkar/ShortcutFinder/releases/latest) sayfasından en son taşınabilir `.zip` paketini indirip `KisayolOnarici.exe` dosyasını çalıştırın (kurulum gerektirmez, Windows 10/11 + .NET 8 Desktop Runtime).
2. Kaynak koddan derlemek için:
   ```powershell
   dotnet build -c Release
   ```

---

## 🇬🇧 Features

- **Smart Cross-Drive & Folder Prediction:** When shortcuts point to an old or unplugged drive (e.g. `F:\Games\...`) and your files now live on `E:\Games\...` (or inside a top-level archive folder like `E:\Backup\Games\...`), Shortcut Finder automatically detects the matching paths on mounted drives right during the scan.
- **One-Click Batch Repair:** Fixes target paths, working directories (*Start in*), and custom icon paths together while preserving launch arguments.
- **Zero False Positives on System Shortcuts:** Safely skips virtual Shell items, UWP links, and valid Windows Installer (MSI) advertised shortcuts.
- **Folder Auto-Locator & Bulk Prefix Replace:** Deep-search any chosen folder by filename + folder similarity, or bulk-replace path prefixes with live validation.
- **Safe Cleanup & Byte-Exact Undo:** Sends unwanted shortcuts to the **Recycle Bin** and supports instant byte-for-byte undo for repairs.

---

## Lisans / License

[MIT](LICENSE) © Bora Şavkar
