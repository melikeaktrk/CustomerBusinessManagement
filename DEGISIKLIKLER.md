# Z Raporu OCR – Doğruluk Düzeltmesi

## Bulunan kök nedenler
1. `ZReportOcrParser.ParseBest` OCR geçişlerinden **tek bir geçişi bütün olarak** seçiyordu. Seçilen (kırpılmış) geçişte
   "ÖKC FİŞLERİ" sayısı okunamamışsa, aynı değer diğer geçişte (veya SAYAÇLAR / ÖDEME BİLGİLERİ'nde) doğru olsa bile
   sonuç `null` kalıyor, ekran/`save()` bunu `0` yazıyordu (4. görsel).
2. Tek bir hane hatası (21.890 → 421.890, KDV 1.989,98 → 21.890, DİĞER 0 → 600, 2.135 → 135) hiçbir yerde
   rapordaki tekrar eden değerlerle karşılaştırılmıyordu (tablodaki 88 fişli satır).
3. Fiş tarihi (TARİH : 25/06/2026) okunmuyor, kayıt her zaman "bugün" tarihiyle yapılıyordu.

## Çözüm
* `Business/ZReportReconciler.cs` (yeni): Z raporunun tekrar eden bölümlerini (GÜNLÜK FİŞ DÖKÜMÜ, KDV BİLGİLERİ,
  DEPARTMAN, ÖDEME BİLGİLERİ, BELGE TİPLERİ, SAYAÇLAR) **tüm OCR geçişlerinden** toplar ve alan bazında oylar:
  * Satış toplamı: 5 farklı yerden oy.
  * Nakit / Kredi: belge tipleri + ödeme bilgileri (Kredi = KREDİ + KAREKOD KART) ve `Satış = Nakit + Kredi + Diğer`.
  * KDV: satışa göre makul aralık ve KDV oranı uyumu.
  * ÖKC fiş adedi: BELGE TİPLERİ, MÜŞTERİ FİŞİ ADETİ, ödeme adetleri toplamı; ödeme adetleri toplamından küçük
    değerler elenir (okunan "10" yerine 70).
  * İptal adedi / tutarı / KDV'si: belge tipleri + sayaçlar.
  * Fiş tarihi okunur ve `ReportDate` olarak döner.
  * Kanıt yoksa değer uydurulmaz, alan boş (null) kalır.
* `Services.cs`: `ParseBest` / `Parse` artık sonucu reconciler'dan geçirir. OCR.space için kontrastı artırılmış ek bir
  tam-görüntü geçişi eklendi (1 MB'ı aşarsa atlanır).
* `DTO/Contracts.cs`: `OcrResult.ReportDate` eklendi (isteğe bağlı).
* `frontend/src/App.tsx`: Onay formundaki değerler düzenlenebilir; okunamayan alan "—/0" yerine boş gösterilip uyarılır.
* `Tests/ApiModuleTests.cs`: 3 yeni regresyon testi (yanlış okunan ÖKC adedi, sapan haneler, geçişler arası birleştirme).

## Yapmanız gerekenler
```powershell
cd backend
dotnet test CustomerBusinessManagement.sln
cd ..\frontend
npm install
npm run build
```
Ardından API'yi yeniden yayınlayın (`backend/publish` ve `wwwroot` bu pakette yoktur; yeniden üretilmelidir).
