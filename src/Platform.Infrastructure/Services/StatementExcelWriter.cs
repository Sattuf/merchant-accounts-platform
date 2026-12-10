using System.Globalization;
using ClosedXML.Excel;
using Platform.Application;

namespace Platform.Infrastructure.Services;

/// <summary>Right-to-left workbook: one sheet per currency (never summed across currencies) plus an informative consolidated sheet.</summary>
public sealed class StatementExcelWriter : IStatementExcelWriter
{
    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.Ordinal)
    {
        ["OpeningBalance"] = "رصيد افتتاحي", ["CreditSale"] = "بيع آجل", ["CreditPurchase"] = "شراء آجل",
        ["PaymentReceived"] = "دفعة مقبوضة", ["PaymentMade"] = "دفعة مدفوعة", ["SalesReturn"] = "مرتجع مبيعات", ["PurchaseReturn"] = "مرتجع مشتريات", ["Adjustment"] = "تسوية",
        ["ConversionLeg"] = "تحويل عملة", ["Reversal"] = "عكس قيد",
    };

    private static readonly Dictionary<string, string> Sides = new(StringComparer.Ordinal)
    {
        ["OnParty"] = "عليه", ["ForParty"] = "له", ["Settled"] = "مسدد",
    };

    public byte[] Write(StatementView statement)
    {
        using var workbook = new XLWorkbook { RightToLeft = true };
        foreach (var section in statement.Sections) Section(workbook, statement, section);
        if (statement.Consolidated is { } c) Consolidated(workbook, statement, c);
        if (workbook.Worksheets.Count == 0) Header(workbook.AddWorksheet("كشف"), statement, "لا توجد حركات");
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static int Header(IXLWorksheet ws, StatementView s, string title)
    {
        ws.RightToLeft = true;
        ws.Cell(1, 1).Value = $"كشف حساب: {s.PartyName}";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = $"التاجر: {s.MerchantName}";
        ws.Cell(3, 1).Value = $"الفترة: {s.Summary.PeriodFrom} — {s.Summary.PeriodTo}";
        ws.Cell(4, 1).Value = title;
        ws.Cell(4, 1).Style.Font.Bold = true;
        return 6;
    }

    private static void Number(IXLCell cell, string value)
    {
        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && value.Length > 0)
        {
            cell.Value = d;
            cell.Style.NumberFormat.Format = "#,##0.####";
        }
        else cell.Value = value;
    }

    private static void Section(XLWorkbook workbook, StatementView s, StatementSectionView section)
    {
        var ws = workbook.AddWorksheet(section.Currency);
        var row = Header(ws, s, $"العملة: {section.Currency}");
        string[] headers = ["التاريخ", "البيان", "النوع", "مدين (عليه)", "دائن (له)", "الرصيد"];
        for (var i = 0; i < headers.Length; i++)
        {
            ws.Cell(row, i + 1).Value = headers[i];
            ws.Cell(row, i + 1).Style.Font.Bold = true;
            ws.Cell(row, i + 1).Style.Fill.BackgroundColor = XLColor.LightGray;
        }
        row++;
        ws.Cell(row, 2).Value = "رصيد أول المدة";
        Number(ws.Cell(row, 6), section.OpeningBalance);
        row++;
        foreach (var line in section.Lines)
        {
            ws.Cell(row, 1).Value = line.Date;
            ws.Cell(row, 2).Value = line.Description ?? "";
            ws.Cell(row, 3).Value = TypeNames.GetValueOrDefault(line.Type, line.Type);
            Number(ws.Cell(row, 4), line.Debit);
            Number(ws.Cell(row, 5), line.Credit);
            Number(ws.Cell(row, 6), line.RunningBalance);
            row++;
        }
        ws.Cell(row, 2).Value = "الرصيد الختامي";
        ws.Cell(row, 2).Style.Font.Bold = true;
        Number(ws.Cell(row, 6), section.ClosingBalance);
        ws.Cell(row, 6).Style.Font.Bold = true;
        ws.Cell(row, 7).Value = Sides.GetValueOrDefault(section.Side, section.Side);
        ws.Columns().AdjustToContents();
    }

    private static void Consolidated(XLWorkbook workbook, StatementView s, ConsolidatedView c)
    {
        var ws = workbook.AddWorksheet("موحد");
        var row = Header(ws, s, $"ما يعادل بـ {c.Currency} (للاطلاع فقط)");
        string[] headers = ["العملة", "الرصيد الأصلي", "السعر", "المعادل"];
        for (var i = 0; i < headers.Length; i++)
        {
            ws.Cell(row, i + 1).Value = headers[i];
            ws.Cell(row, i + 1).Style.Font.Bold = true;
        }
        row++;
        foreach (var line in c.Lines)
        {
            ws.Cell(row, 1).Value = line.Currency;
            Number(ws.Cell(row, 2), line.OriginalBalance);
            ws.Cell(row, 3).Value = line.Rate?.AppliedRate ?? "—";
            Number(ws.Cell(row, 4), line.Equivalent);
            row++;
        }
        ws.Cell(row, 1).Value = "المجموع";
        Number(ws.Cell(row, 4), c.Total);
        ws.Cell(row + 2, 1).Value = c.Disclaimer;
        ws.Columns().AdjustToContents();
    }
}
