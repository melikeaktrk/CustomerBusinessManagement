using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CustomerBusinessManagement.DTO;

namespace CustomerBusinessManagement.Business;

/// <summary>
/// Z raporu aynı değeri birden fazla yerde tekrar eder (günlük döküm, KDV bilgileri, departmanlar,
/// ödeme bilgileri, belge tipleri, sayaçlar). Bu sınıf tüm OCR geçişlerinden bu kopyaları toplar,
/// her alan için oy çokluğu ve matematiksel tutarlılık (Satış = Nakit + Kredi + Diğer, KDV oranı,
/// ödeme adetleri toplamı = ÖKC fiş adedi) ile en güvenilir değeri seçer. Tek bir OCR geçişindeki
/// bozuk bir hane (421.890, "ÖKC FİŞLERİ 10" gibi) diğer kopyalar tarafından düzeltilir.
/// Kanıt yoksa değer uydurulmaz; alan boş (null) kalır.
/// </summary>
internal static class ZReportReconciler
{
    private enum Kind
    {
        None, HDaily, HKdv, HDept, HPay, HBelge, HCount,
        Toplam, TopKdv, Miktar, Nakit, Kredi, Karekod, Diger, Okc, KdvTop, SatisTop,
        Iptal, Musteri, SatisIptal, SatisIptalTutar, Mali, KdvRow
    }

    private static readonly (string Label, Kind Kind)[] Labels =
    [
        ("gunluk fis dokumu", Kind.HDaily),
        ("kdv bilgileri", Kind.HKdv),
        ("departman bilgileri", Kind.HDept),
        ("odeme bilgileri", Kind.HPay),
        ("belge tipleri", Kind.HBelge),
        ("sayaclar", Kind.HCount),
        ("toplam", Kind.Toplam),
        ("topkdv", Kind.TopKdv),
        ("miktari", Kind.Miktar),
        ("nakit", Kind.Nakit),
        ("kredi", Kind.Kredi),
        ("karekod kart", Kind.Karekod),
        ("diger", Kind.Diger),
        ("okc fisleri", Kind.Okc),
        ("kdv toplami", Kind.KdvTop),
        ("satis toplami", Kind.SatisTop),
        ("iptal", Kind.Iptal),
        ("musteri fisi adeti", Kind.Musteri),
        ("satis iptal", Kind.SatisIptal),
        ("satis iptal tutar", Kind.SatisIptalTutar),
        ("mali fis adet", Kind.Mali),
        ("kdv", Kind.KdvRow),
    ];

    private static readonly decimal[] CommonVatRates = [1m, 8m, 10m, 18m, 20m];

    private sealed class Pool
    {
        private readonly List<(decimal Value, double Weight)> items = new();

        public void Add(decimal? value, double weight = 1.0)
        {
            if (value.HasValue) items.Add((decimal.Round(value.Value, 2), weight));
        }

        public bool IsEmpty => items.Count == 0;

        public Dictionary<decimal, double> Votes(Func<decimal, bool>? accept = null)
        {
            var votes = new Dictionary<decimal, double>();
            foreach (var (value, weight) in items)
            {
                if (accept is not null && !accept(value)) continue;
                votes[value] = votes.GetValueOrDefault(value) + weight;
            }
            return votes;
        }

        public static List<(decimal Value, double Weight)> Top(Dictionary<decimal, double> votes, int count) =>
            votes.OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key)
                .Take(count)
                .Select(pair => (pair.Key, pair.Value))
                .ToList();

        public decimal? Best(Func<decimal, bool>? accept = null)
        {
            var top = Top(Votes(accept), 1);
            return top.Count == 0 ? null : top[0].Value;
        }
    }

    private sealed class PaymentMethod
    {
        public bool IsCash { get; init; }
        public int? Count { get; init; }
        public decimal? Total { get; set; }
    }

    private sealed class Scan
    {
        public List<decimal> SalesBelge { get; } = new();
        public List<decimal> SalesDaily { get; } = new();
        public List<decimal> SalesKdv { get; } = new();
        public decimal? SalesDept { get; set; }
        public List<decimal> CashBelge { get; } = new();
        public List<decimal> CardBelge { get; } = new();
        public List<decimal> OtherBelge { get; } = new();
        public List<decimal> VatBelge { get; } = new();
        public List<decimal> VatDaily { get; } = new();
        public List<decimal> VatKdv { get; } = new();
        public List<int> OkcBelge { get; } = new();
        public List<int> OkcCounter { get; } = new();
        public List<int> CancelCountBelge { get; } = new();
        public List<int> CancelCountCounter { get; } = new();
        public List<decimal> CancelSalesBelge { get; } = new();
        public List<decimal> CancelSalesCounter { get; } = new();
        public List<decimal> CancelVatBelge { get; } = new();
        public List<PaymentMethod> Methods { get; } = new();
    }

    public static OcrResult Apply(
        OcrResult baseline,
        IReadOnlyList<string> texts,
        IReadOnlyList<OcrResult> baselines)
    {
        var scans = texts.Select(ScanText).ToList();

        var sales = new Pool();
        var cash = new Pool();
        var card = new Pool();
        var other = new Pool();
        var vat = new Pool();
        var okc = new Pool();
        var cancelCount = new Pool();
        var cancelSales = new Pool();
        var cancelVat = new Pool();
        var okcMin = 0;

        foreach (var scan in scans)
        {
            foreach (var value in scan.SalesBelge) sales.Add(value);
            foreach (var value in scan.SalesDaily) sales.Add(value);
            foreach (var value in scan.SalesKdv) sales.Add(value);
            sales.Add(scan.SalesDept);
            foreach (var value in scan.CashBelge) cash.Add(value);
            foreach (var value in scan.CardBelge) card.Add(value);
            foreach (var value in scan.OtherBelge) other.Add(value);
            foreach (var value in scan.VatBelge) vat.Add(value);
            foreach (var value in scan.VatDaily) vat.Add(value);
            foreach (var value in scan.VatKdv) vat.Add(value);
            foreach (var value in scan.OkcBelge) okc.Add(value);
            foreach (var value in scan.OkcCounter) okc.Add(value, 1.03);
            foreach (var value in scan.CancelCountBelge) cancelCount.Add(value);
            foreach (var value in scan.CancelCountCounter) cancelCount.Add(value, 1.03);
            foreach (var value in scan.CancelSalesBelge) cancelSales.Add(value);
            foreach (var value in scan.CancelSalesCounter) cancelSales.Add(value, 1.03);
            foreach (var value in scan.CancelVatBelge) cancelVat.Add(value);

            var methods = scan.Methods;
            if (methods.Count >= 2 && methods.All(method => method.Total.HasValue))
                sales.Add(methods.Sum(method => method.Total!.Value));
            var cashMethods = methods.Where(method => method.IsCash && method.Total.HasValue).ToList();
            if (cashMethods.Count > 0) cash.Add(cashMethods.Sum(method => method.Total!.Value));
            var cardMethods = methods.Where(method => !method.IsCash).ToList();
            if (cardMethods.Count > 0 && cardMethods.All(method => method.Total.HasValue))
                card.Add(cardMethods.Sum(method => method.Total!.Value));
            if (methods.Count >= 2 && methods.All(method => method.Count.HasValue))
                okc.Add(methods.Sum(method => method.Count!.Value), 1.02);
            okcMin = Math.Max(okcMin, methods.Sum(method => method.Count ?? 0));
        }

        foreach (var item in baselines)
        {
            sales.Add(item.SatisToplami, 0.5);
            cash.Add(item.Nakit, 0.5);
            card.Add(item.Kredi, 0.5);
            other.Add(item.Diger, 0.5);
            vat.Add(item.KdvToplami, 0.5);
            okc.Add(item.OksFisleriCount, 0.5);
            cancelCount.Add(item.IptalCount, 0.5);
            cancelSales.Add(item.IptalSatisToplami, 0.5);
            cancelVat.Add(item.IptalKdvToplami, 0.5);
        }

        var reportDate = texts.Select(ParseDate).FirstOrDefault(date => date.HasValue);

        // Kanıt yoksa (ör. Z raporu olmayan serbest metin) mevcut ayrıştırıcı sonucunu koru.
        var hasReceiptEvidence = scans.Any(scan =>
            scan.SalesBelge.Count > 0 || scan.Methods.Count > 0 || scan.OkcCounter.Count > 0
            || scan.OkcBelge.Count > 0 || scan.SalesDaily.Count > 0);
        if (!hasReceiptEvidence)
            return reportDate.HasValue ? baseline with { ReportDate = reportDate } : baseline;

        // 1) Satış toplamı: en çok tekrar eden değer.
        var salesVotes = sales.Votes();
        decimal? salesTotal = salesVotes.Count == 0 ? null : Pool.Top(salesVotes, 1)[0].Value;

        // 2) Nakit / Kredi: oy + (Satış = Nakit + Kredi + Diğer) tutarlılığı.
        var cashVotes = cash.Votes();
        var cardVotes = card.Votes();
        var otherVotes = other.Votes();
        var cashOptions = Options(cashVotes);
        var cardOptions = Options(cardVotes);
        decimal? cashTotal = null;
        decimal? cardTotal = null;
        var bestScore = double.NegativeInfinity;
        foreach (var (cashValue, cashWeight) in cashOptions)
        {
            foreach (var (cardValue, cardWeight) in cardOptions)
            {
                var score = cashWeight + cardWeight;
                if (salesTotal.HasValue && cashValue.HasValue && cardValue.HasValue)
                {
                    var rest = decimal.Round(salesTotal.Value - cashValue.Value - cardValue.Value, 2);
                    if (Math.Abs(rest) < 0.005m
                        || (rest >= 0m && otherVotes.Keys.Any(value => Math.Abs(rest - value) < 0.01m)))
                        score += 1.5;
                }
                if (score > bestScore
                    || (score == bestScore && (cashValue ?? 0m) < (cashTotal ?? 0m)))
                {
                    bestScore = score;
                    cashTotal = cashValue;
                    cardTotal = cardValue;
                }
            }
        }

        // Ödeme toplamları, OCR'ın üst bölümde yanlış bir satış adayı üretmesi
        // durumunda güvenilir bir matematiksel çapraz kontroldür.
        var paymentSalesCandidate = salesVotes.Keys
            .Where(salesValue => cashTotal.HasValue && cardTotal.HasValue)
            .Where(salesValue =>
                Math.Abs(salesValue - cashTotal.Value - cardTotal.Value
                    - otherVotes.Keys.FirstOrDefault(value =>
                        Math.Abs(salesValue - cashTotal.Value - cardTotal.Value - value) < 0.01m)) < 0.01m)
            .OrderByDescending(value => salesVotes[value])
            .FirstOrDefault();
        if (paymentSalesCandidate != 0m
            && salesVotes.GetValueOrDefault(paymentSalesCandidate) >= 1)
            salesTotal = paymentSalesCandidate;

        // 3) Diğer: hesaplanan fark güçlü kanıtla desteklenirse onu, yoksa okunan DİĞER değerini kullan.
        decimal? otherTotal;
        var otherPick = other.Best();
        decimal? computedOther = salesTotal.HasValue && cashTotal.HasValue && cardTotal.HasValue
            && salesTotal.Value - cashTotal.Value - cardTotal.Value >= -0.005m
                ? decimal.Round(Math.Max(salesTotal.Value - cashTotal.Value - cardTotal.Value, 0m), 2)
                : null;
        var strong = salesTotal.HasValue && cashTotal.HasValue && cardTotal.HasValue
            && salesVotes.GetValueOrDefault(salesTotal.Value) >= 2
            && cashVotes.GetValueOrDefault(cashTotal.Value) >= 2
            && cardVotes.GetValueOrDefault(cardTotal.Value) >= 2;
        if (computedOther.HasValue
            && (strong || !otherPick.HasValue
                || Math.Abs(computedOther.Value - otherPick.Value) < 0.005m
                || otherVotes.GetValueOrDefault(otherPick.Value) < 2))
            otherTotal = computedOther;
        else
            otherTotal = otherPick ?? computedOther;

        // 4) KDV: satışa göre makul aralıktaki adaylar arasından oy çokluğu.
        bool VatPlausible(decimal value) =>
            !salesTotal.HasValue || salesTotal.Value <= 0m
            || (value >= salesTotal.Value * 0.0099m && value <= salesTotal.Value * 0.1667m);
        var vatVotes = vat.Votes(VatPlausible);
        if (vatVotes.Count == 0) vatVotes = vat.Votes();
        decimal RateDistance(decimal value) => !salesTotal.HasValue
            ? 0m
            : CommonVatRates.Min(rate => Math.Abs(value - salesTotal.Value * rate / (100m + rate)));
        decimal? vatTotal = vatVotes.Count == 0
            ? null
            : vatVotes.OrderByDescending(pair => pair.Value)
                .ThenBy(pair => RateDistance(pair.Key))
                .First().Key;

        // 5) ÖKC fiş adedi: ödeme adetleri toplamından küçük olamaz (ör. 70 yerine okunan 10 elenir).
        bool IsReceiptCount(decimal value) =>
            value >= okcMin && value <= 200000m
            && (value > 0m || !salesTotal.HasValue || salesTotal.Value == 0m)
            && value == decimal.Truncate(value);
        var okcVotes = okc.Votes(IsReceiptCount);
        var counterOkc = scans.SelectMany(scan => scan.OkcCounter)
            .Where(value => IsReceiptCount(value))
            .GroupBy(value => value)
            .OrderByDescending(group => group.Count())
            .Select(group => (decimal?)group.Key)
            .FirstOrDefault();
        // The focused document-type OCR pass is more reliable for this field than
        // a noisy full-page pass that commonly turns the leading 7 into 1.
        decimal? okcPick = counterOkc
            ?? (okcVotes.Count == 0
                ? null
                : okcVotes.OrderByDescending(pair => pair.Value)
                    .ThenByDescending(pair => pair.Key)
                    .First().Key);
        // Ödeme bölümündeki adetlerden biri OCR tarafından atlanabilir (ör. NAKİT
        // satırındaki "21" okunmadığında toplam 49 olur). Belge tipleri bölümündeki
        // açık ÖKC adedini, çapraz doğrulama adayı bulunamazsa boş bırakma.
        okcPick ??= okc.Best(value =>
            value >= 0m
            && value <= 200000m
            && value == decimal.Truncate(value));

        // 6) İptaller.
        var counterCancel = scans.SelectMany(scan => scan.CancelCountCounter)
            .Where(value => value >= 0m && value <= 100000m && value == decimal.Truncate(value))
            .GroupBy(value => value)
            .OrderByDescending(group => group.Count())
            .Select(group => (decimal?)group.Key)
            .FirstOrDefault();
        decimal? cancelCountPick = counterCancel
            ?? cancelCount.Best(value => value >= 0m && value <= 100000m
                && value == decimal.Truncate(value));
        decimal? cancelSalesPick = cancelSales.Best(value =>
            !salesTotal.HasValue || value <= salesTotal.Value + 0.005m);
        decimal? cancelVatPick = cancelVat.Best(value =>
            !cancelSalesPick.HasValue || cancelSalesPick.Value <= 0m
            || (value >= cancelSalesPick.Value * 0.0099m && value <= cancelSalesPick.Value * 0.1667m));

        var documentSales = salesTotal ?? baseline.SatisToplami;
        var documentVat = vatTotal ?? baseline.KdvToplami;
        var gross = baseline.GrossSales is null || baseline.GrossSales == baseline.SatisToplami
            ? documentSales
            : baseline.GrossSales;
        var totalVat = baseline.TotalVat is null || baseline.TotalVat == baseline.KdvToplami
            ? documentVat
            : baseline.TotalVat;
        var net = baseline.NetSales is null
            || (baseline.GrossSales.HasValue && baseline.TotalVat.HasValue
                && baseline.NetSales == baseline.GrossSales - baseline.TotalVat)
                ? (gross.HasValue && totalVat.HasValue ? gross - totalVat : baseline.NetSales)
                : baseline.NetSales;

        return baseline with
        {
            GrossSales = gross,
            TotalVat = totalVat,
            NetSales = net,
            CashAmount = cashTotal ?? baseline.Nakit,
            CardAmount = cardTotal ?? baseline.Kredi,
            TotalAmount = documentSales ?? baseline.TotalAmount,
            OksFisleriCount = okcPick.HasValue ? decimal.ToInt32(okcPick.Value) : null,
            KdvToplami = documentVat,
            SatisToplami = documentSales,
            Diger = otherTotal ?? baseline.Diger,
            IptalCount = cancelCountPick.HasValue ? decimal.ToInt32(cancelCountPick.Value) : null,
            IptalKdvToplami = cancelVatPick,
            IptalSatisToplami = cancelSalesPick,
            Nakit = cashTotal ?? baseline.Nakit,
            Kredi = cardTotal ?? baseline.Kredi,
            ReportDate = reportDate ?? baseline.ReportDate,
        };
    }

    private static List<(decimal? Value, double Weight)> Options(Dictionary<decimal, double> votes)
    {
        var top = Pool.Top(votes, 4);
        if (top.Count == 0) return new List<(decimal? Value, double Weight)> { (null, 0.0) };
        return top.Select(item => ((decimal?)item.Value, item.Weight)).ToList();
    }

    // ---------- Satır tarayıcı ----------

    private static Scan ScanText(string text)
    {
        var scan = new Scan();
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        var mode = string.Empty;
        var belgeVat = new List<decimal>();
        var belgeSales = new List<decimal>();
        var departments = new List<decimal>();
        var departmentSeen = false;

        for (var index = 0; index < lines.Length; index++)
        {
            var (kind, tail) = Classify(lines[index]);
            var next = index + 1 < lines.Length ? Classify(lines[index + 1]).Kind : Kind.None;
            if (kind == Kind.None) continue;

            // Bazı OCR çıktılarında değer etiketin altındaki satıra kayar ("ÖKC FİŞLERİ" / "70").
            if (kind is not (Kind.HDaily or Kind.HKdv or Kind.HDept or Kind.HPay or Kind.HBelge or Kind.HCount)
                && !Regex.IsMatch(tail, @"\d")
                && index + 1 < lines.Length)
            {
                var nextValue = Normalize(lines[index + 1]).Trim();
                if (Regex.IsMatch(nextValue, @"^[*#¥+\s]*\d[\d.,\s]*$"))
                    tail = nextValue;
            }

            switch (kind)
            {
                case Kind.HDaily: mode = "daily"; continue;
                case Kind.HKdv: mode = "kdv"; continue;
                case Kind.HDept: mode = "dept"; departmentSeen = true; continue;
                case Kind.HPay: mode = "pay"; continue;
                case Kind.HBelge: mode = "belge"; continue;
                case Kind.HCount: mode = "count"; continue;
            }

            if (kind == Kind.Okc) mode = "belge";
            if (kind is Kind.Musteri or Kind.SatisIptal or Kind.SatisIptalTutar) mode = "count";
            if (kind == Kind.Toplam && next == Kind.TopKdv) mode = "daily";
            if ((kind is Kind.Nakit or Kind.Kredi or Kind.Karekod) && mode != "belge" && !IsMoney(tail))
                mode = "pay";

            if (mode == "belge")
            {
                switch (kind)
                {
                    case Kind.Okc:
                        if (!IsMoney(tail) && ParseCount(tail) is { } okcCount) scan.OkcBelge.Add(okcCount);
                        break;
                    case Kind.KdvTop or Kind.KdvRow:
                        if (MoneyAfterMarker(tail) is { } belgeVatValue) belgeVat.Add(belgeVatValue);
                        break;
                    case Kind.SatisTop:
                        if (MoneyAfterMarker(tail) is { } belgeSalesValue) belgeSales.Add(belgeSalesValue);
                        break;
                    case Kind.Nakit:
                        if (MoneyAfterMarker(tail) is { } cashValue) scan.CashBelge.Add(cashValue);
                        break;
                    case Kind.Kredi:
                        if (MoneyAfterMarker(tail) is { } cardValue) scan.CardBelge.Add(cardValue);
                        break;
                    case Kind.Diger:
                        if (MoneyAfterMarker(tail) is { } otherValue) scan.OtherBelge.Add(otherValue);
                        break;
                    case Kind.Iptal:
                        if (!IsMoney(tail) && ParseCount(tail) is { } cancelCount)
                            scan.CancelCountBelge.Add(cancelCount);
                        break;
                }
            }
            else if (mode == "daily")
            {
                if (kind == Kind.Toplam && MoneyAfterMarker(tail) is { } dailySales) scan.SalesDaily.Add(dailySales);
                if (kind == Kind.TopKdv && MoneyAfterMarker(tail) is { } dailyVat) scan.VatDaily.Add(dailyVat);
            }
            else if (mode == "kdv")
            {
                if (kind == Kind.KdvRow && MoneyAfterMarker(tail) is { } kdvVat) scan.VatKdv.Add(kdvVat);
                if (kind == Kind.Toplam && MoneyAfterMarker(tail) is { } kdvSales) scan.SalesKdv.Add(kdvSales);
            }
            else if (mode == "dept")
            {
                if (kind == Kind.Toplam && MoneyAfterMarker(tail) is { } departmentTotal)
                    departments.Add(departmentTotal);
            }
            else if (mode == "pay")
            {
                if (kind is Kind.Nakit or Kind.Kredi or Kind.Karekod)
                {
                    scan.Methods.Add(new PaymentMethod
                    {
                        IsCash = kind == Kind.Nakit,
                        Count = IsMoney(tail) ? null : ParseCount(tail),
                    });
                }
                else if (kind == Kind.Toplam && scan.Methods.Count > 0 && scan.Methods[^1].Total is null)
                {
                    scan.Methods[^1].Total = MoneyAfterMarker(tail);
                }
            }
            else if (mode == "count")
            {
                if (kind == Kind.Musteri && ParseCount(tail) is { } customerReceipts) scan.OkcCounter.Add(customerReceipts);
                if (kind == Kind.SatisIptal && ParseCount(tail) is { } cancelledReceipts)
                    scan.CancelCountCounter.Add(cancelledReceipts);
                if (kind == Kind.SatisIptalTutar && MoneyAfterMarker(tail) is { } cancelledAmount)
                    scan.CancelSalesCounter.Add(cancelledAmount);
            }
        }

        if (belgeSales.Count > 0) scan.SalesBelge.Add(belgeSales[0]);
        if (belgeSales.Count > 1) scan.CancelSalesBelge.Add(belgeSales[1]);
        if (belgeVat.Count > 0) scan.VatBelge.Add(belgeVat[0]);
        if (belgeVat.Count > 1) scan.CancelVatBelge.Add(belgeVat[1]);
        if (departmentSeen && departments.Count > 0) scan.SalesDept = departments.Sum();
        return scan;
    }

    private static (Kind Kind, string Tail) Classify(string line)
    {
        var normalized = Normalize(line);
        normalized = Regex.Replace(normalized, "^[^a-z]+", string.Empty);
        var prefix = Regex.Match(normalized, @"^[^0-9*#¥+%]*");
        var tail = normalized[prefix.Length..];
        var label = Regex.Replace(prefix.Value, "[^a-z]+", " ").Trim();
        var tokens = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 1)
        {
            var kept = tokens.Where(token => token.Length > 1).ToArray();
            if (kept.Length > 0) label = string.Join(' ', kept);
        }
        if (label.Length == 0) return (Kind.None, tail);

        // OCR can repeat or append the terminal label ("OKC OKC FİŞLERİ ADEDİ").
        // Match the stable semantic parts before fuzzy matching the complete prefix.
        if (Regex.IsMatch(label, @"\bokc\b.*\bfisleri\b"))
            return (Kind.Okc, tail);

        var best = Kind.None;
        var bestDistance = 9.0;
        foreach (var (candidate, kind) in Labels)
        {
            var distance = Distance(label, candidate);
            var limit = candidate.Length <= 5 ? 0.25 : 0.36;
            if (distance <= limit && distance < bestDistance)
            {
                best = kind;
                bestDistance = distance;
            }
        }
        if (best == Kind.None && Regex.IsMatch(label, "^(?:k[dov][vyn]|kv)$")) best = Kind.KdvRow;
        return (best, tail);
    }

    private static double Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(
                    Math.Min(previous[j] + 1, current[j - 1] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            (previous, current) = (current, previous);
        }
        return (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }

    private static bool IsMoney(string tail) =>
        Regex.IsMatch(tail, "[*#¥+]") || Regex.IsMatch(tail, @"\d[.,]\d{1,2}(?!\d)");

    private static int? ParseCount(string tail)
    {
        var match = Regex.Match(tail.Replace('b', '8'), @"\d{1,7}");
        return match.Success && int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : null;
    }

    private static decimal? MoneyAfterMarker(string tail)
    {
        var marker = tail.LastIndexOfAny(['*', '#', '¥', '+']);
        return ParseMoney(marker >= 0 ? tail[(marker + 1)..] : tail);
    }

    /// <summary>Fiş tutarları her zaman 2 ondalıklıdır; kaybolan ayraçlara (9.01500, 12000) dayanıklıdır.</summary>
    private static decimal? ParseMoney(string tail)
    {
        var text = Regex.Replace(tail.Replace('b', '8'), @"\s*([.,])\s*", "$1");
        var match = Regex.Match(text, @"\d[\d.,\s]*");
        if (!match.Success) return null;
        var group = match.Value.Trim().TrimEnd('.', ',');
        var digits = Regex.Replace(group, @"\D", string.Empty);
        if (digits.Length == 0 || digits.Length > 13) return null;

        string number;
        var decimals = Regex.Match(group, @"^(.*\d)[.,\s](\d{1,2})$");
        if (decimals.Success)
            number = Regex.Replace(decimals.Groups[1].Value, @"\D", string.Empty) + "." + decimals.Groups[2].Value;
        else if (Regex.IsMatch(group, @"^\d{1,3}([.,\s]\d{3})+$"))
            number = digits;
        else if (digits.Length >= 3)
            number = digits[..^2] + "." + digits[^2..];
        else
            number = digits;

        return decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
            ? amount
            : null;
    }

    private static DateTime? ParseDate(string text)
    {
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Take(25)
            .ToList();
        foreach (var line in lines.OrderByDescending(line => Normalize(line).Contains("tar", StringComparison.Ordinal)))
        {
            var match = Regex.Match(line, @"(\d{2})\s*[/.\-]\s*(\d{2})\s*[/.\-]\s*(20\d{2})");
            if (!match.Success) continue;
            if (DateTime.TryParseExact(
                    $"{match.Groups[1].Value}/{match.Groups[2].Value}/{match.Groups[3].Value}",
                    "dd/MM/yyyy",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date))
                return date;
        }
        return null;
    }

    private static string Normalize(string value)
    {
        var decomposed = value
            .Replace('İ', 'i')
            .Replace('ı', 'i')
            .Replace('I', 'i')
            .ToLowerInvariant()
            .Normalize(NormalizationForm.FormD);
        return string.Concat(decomposed.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark))
            .Normalize(NormalizationForm.FormC);
    }
}
