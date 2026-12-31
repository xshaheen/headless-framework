// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using System.Xml;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// The parts of an open <c>.xlsx</c> package that every worksheet shares: sheet names, number formats, the date
/// system, and the shared strings.
/// </summary>
internal sealed class XlsxWorkbook : IDisposable
{
    private const string _TransitionalRelationships =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private const string _StrictRelationships = "http://purl.oclc.org/ooxml/officeDocument/relationships/";

    private readonly ZipArchive _archive;
    private readonly Dictionary<string, ZipArchiveEntry> _entries = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly List<Sheet> _sheets = [];
    private XlsxNumberFormat[] _cellFormats = [];

    private XlsxWorkbook(ZipArchive archive, XlsxMemoryBudget budget)
    {
        _archive = archive;
        Budget = budget;
        foreach (var entry in archive.Entries)
        {
            _entries.TryAdd(entry.FullName, entry);
        }
    }

    public XlsxMemoryBudget Budget { get; }

    /// <summary>Gets the sheets in workbook order, hidden ones included.</summary>
    public IReadOnlyList<Sheet> Sheets => _sheets;

    /// <summary>Gets whether day 0 is 1904-01-01 instead of the end of 1899.</summary>
    public bool Uses1904Dates { get; private set; }

    public XlsxSharedStrings SharedStrings { get; private set; } = null!;

    public static XlsxWorkbook Open(Stream stream, bool ownsStream, XlsxMemoryBudget budget)
    {
        var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: !ownsStream);
        try
        {
            var workbook = new XlsxWorkbook(archive, budget);
            workbook._Load();

            return workbook;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// <summary>Returns the number format of the cell style, or none for a style the workbook never declared.</summary>
    public XlsxNumberFormat GetFormat(int styleIndex) =>
        // Style 0 is the workbook default, which most cells do not even name, so it is always General.
        styleIndex > 0
        && styleIndex < _cellFormats.Length
            ? _cellFormats[styleIndex]
            : default;

    /// <summary>Opens the worksheet XML, or returns <see langword="null" /> when the package does not hold it.</summary>
    public XlsxXmlPart? OpenSheet(int index) =>
        _FindEntry(_sheets[index].PartName) is { } entry ? XlsxXmlPart.Open(entry, Budget) : null;

    public void Dispose()
    {
        SharedStrings?.Dispose();
        _archive.Dispose();
    }

    private void _Load()
    {
        var workbookPart = _FindWorkbookPart();
        var workbookEntry = _FindEntry(workbookPart) ?? throw new InvalidDataException("The workbook part is missing.");

        var folderLength = workbookPart.AsSpan().LastIndexOf('/') + 1;
        var folder = workbookPart[..folderLength];
        var relationshipsPart = $"{folder}_rels/{workbookPart[folderLength..]}.rels";
        var relationshipsEntry = _FindEntry(relationshipsPart)
            ?? throw new InvalidDataException("The workbook relationships are missing.");

        var stylesPart = "xl/styles.xml";
        var sharedStringsPart = "xl/sharedStrings.xml";
        var worksheetParts = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (id, type, target) in _ReadRelationships(relationshipsEntry))
        {
            // Counted first: a long folder name repeats in the path of every sheet.
            Budget.Charge(XlsxMemoryBudget.SizeOf(folder.Length + target.Length));
            var part = _IsRooted(target) ? target[1..] : folder + target;
            switch (type)
            {
                case "worksheet":
                    if (!worksheetParts.TryAdd(id, part))
                    {
                        throw new InvalidDataException("Two workbook relationships have the same id.");
                    }

                    break;
                case "styles":
                    stylesPart = part;
                    break;
                case "sharedStrings":
                    sharedStringsPart = part;
                    break;
            }
        }

        _LoadSheets(workbookEntry, worksheetParts);
        if (_FindEntry(stylesPart) is { } stylesEntry)
        {
            _LoadStyles(stylesEntry);
        }

        SharedStrings = new XlsxSharedStrings(_FindEntry(sharedStringsPart), Budget);
    }

    private string _FindWorkbookPart()
    {
        string? target = null;
        if (_FindEntry("_rels/.rels") is { } entry)
        {
            foreach (var relationship in _ReadRelationships(entry))
            {
                if (target is null && string.Equals(relationship.Type, "officeDocument", StringComparison.Ordinal))
                {
                    target = relationship.Target;
                }
            }
        }

        return target?.TrimStart('/', '\\') ?? "xl/workbook.xml";
    }

    private void _LoadSheets(ZipArchiveEntry entry, Dictionary<string, string> worksheetParts)
    {
        using var part = XlsxXmlPart.Open(entry, Budget);
        while (part.Read())
        {
            if (part.IsStart("workbookPr", depth: 1))
            {
                Uses1904Dates = part.GetAttribute("date1904") is "1" or "true";
            }
            else if (part.IsStart("sheet", depth: 2))
            {
                // Excel refuses a sheet without a numeric id, so the workbook is damaged.
                _ = int.Parse(part.GetAttribute("sheetId") ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture);
                var relationshipId = part.GetAttribute("id")
                    ?? throw new InvalidDataException("A sheet has no relationship id.");

                // Chart and dialog sheets have no cells, and their relationship is not a worksheet.
                if (worksheetParts.TryGetValue(relationshipId, out var partName))
                {
                    var name = part.GetAttribute("name") ?? "";
                    Budget.Charge(XlsxMemoryBudget.SizeOf(name.Length));
                    _sheets.Add(new Sheet(XlsxTabularWriter.DecodeXstring(name), partName));
                }
            }
        }
    }

    private void _LoadStyles(ZipArchiveEntry entry)
    {
        var formats = new Dictionary<int, XlsxNumberFormat>();
        foreach (var id in XlsxNumberFormat.BuiltInDateIds)
        {
            formats[id] = new XlsxNumberFormat(IsDate: true, PaddedDigits: 0);
        }

        var formatIds = new List<int>();
        using var part = XlsxXmlPart.Open(entry, Budget);
        while (part.Read())
        {
            // Conditional formats declare number formats too, so only the direct children of these two lists count.
            if (part.Xml.Depth != 1 || part.Xml.IsEmptyElement)
            {
                continue;
            }

            if (part.IsStart("numFmts"))
            {
                while (part.ReadInside(1))
                {
                    // At any depth, because Excel wraps the formats that name a newer currency in mc:AlternateContent.
                    if (part.IsStart("numFmt"))
                    {
                        Budget.Charge(3 * sizeof(int));
                        var id = int.Parse(
                            part.GetAttribute("numFmtId") ?? "",
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture
                        );
                        if (!XlsxNumberFormat.IsBuiltIn(id))
                        {
                            formats.TryAdd(id, XlsxNumberFormat.Parse(part.GetAttribute("formatCode") ?? ""));
                        }
                    }
                }
            }
            else if (part.IsStart("cellXfs"))
            {
                while (part.ReadInside(1))
                {
                    if (part.Xml.Depth == 2 && part.Xml.NodeType == XmlNodeType.Element)
                    {
                        Budget.Charge(3 * sizeof(int));
                        var isNumber = int.TryParse(
                            part.GetAttribute("numFmtId"),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var id
                        );
                        formatIds.Add(isNumber ? id : 0);
                    }
                }
            }
        }

        _cellFormats = [.. formatIds.Select(id => formats.GetValueOrDefault(id))];
    }

    private List<(string Id, string Type, string Target)> _ReadRelationships(ZipArchiveEntry entry)
    {
        var relationships = new List<(string Id, string Type, string Target)>();
        using var part = XlsxXmlPart.Open(entry, Budget);
        while (part.Read())
        {
            if (!part.IsStart("Relationship", depth: 1))
            {
                continue;
            }

            var type = part.GetAttribute("Type") ?? "";
            var kind =
                type.StartsWith(_TransitionalRelationships, StringComparison.Ordinal)
                    ? type[_TransitionalRelationships.Length..]
                : type.StartsWith(_StrictRelationships, StringComparison.Ordinal) ? type[_StrictRelationships.Length..]
                : null;

            if (kind is "officeDocument" or "worksheet" or "styles" or "sharedStrings")
            {
                var id = part.GetAttribute("Id") ?? "";
                var target = part.GetAttribute("Target") ?? "";
                Budget.Charge(XlsxMemoryBudget.SizeOf(id.Length) + XlsxMemoryBudget.SizeOf(target.Length));
                relationships.Add((id, kind, target));
            }
        }

        return relationships;
    }

    private ZipArchiveEntry? _FindEntry(string name) =>
        _entries.TryGetValue(name, out var entry) ? entry
        : _IsRooted(name) && _entries.TryGetValue(name[1..], out entry) ? entry
        : null;

    private static bool _IsRooted(string path) => path is ['/' or '\\', ..];

    internal sealed record Sheet(string Name, string PartName);
}
