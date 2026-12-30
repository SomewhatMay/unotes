using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Storage;

namespace UNotes.Core.Packaging;

public sealed record UnotesExportResult(
    string OutputPath,
    int PageCount,
    int StrokeCount,
    int ObjectCount,
    int AssetCount,
    long FileSizeBytes,
    IReadOnlyList<string> Warnings);

public sealed record UnotesImportResult(
    NotebookModel Notebook,
    int PageCount,
    int StrokeCount,
    int ObjectCount,
    int AssetCount,
    IReadOnlyList<string> Warnings);

public sealed record UnotesImportOptions(
    long MaxTotalDecompressedBytes = 512L * 1024 * 1024,
    long MaxSingleEntryBytes = 256L * 1024 * 1024,
    long MaxJsonEntryBytes = 32L * 1024 * 1024,
    int MaxEntryCount = 20_000);

public sealed class UnotesPackageException : Exception
{
    public UnotesPackageException(string message) : base(message) { }
    public UnotesPackageException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Exports and imports single-file, versioned, re-editable <c>.unotes</c> v1 packages.
/// </summary>
public static class UnotesPackageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static UnotesExportResult ExportNotebook(
        SqliteStore store,
        Guid notebookId,
        string outputPath,
        UnotesInkCodec.InkEncodeOptions? inkOptions = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Output path must not be empty.", nameof(outputPath));

        var doc = store.LoadDocument(notebookId)
            ?? throw new UnotesPackageException("The selected notebook could not be found.");

        var pages = doc.Pages
            .Where(p => !p.IsDeleted)
            .OrderBy(p => p.PageIndex)
            .ToList();

        if (pages.Count == 0)
        {
            var (w, h) = doc.ToNotebookModel().GetDefaultPageDimensions();
            pages.Add(new PageModel
            {
                PageId = Guid.NewGuid(),
                NotebookId = doc.Id,
                PageIndex = 0,
                Width = w,
                Height = h,
                Template = doc.PaperTemplate,
                PaperColor = doc.PaperColor
            });
        }

        // Load active (non-deleted) strokes and canvas objects only; tombstones & FTS are excluded.
        var allStrokes = store.LoadStrokes(notebookId, includeDeleted: false);
        var allObjects = store.LoadCanvasObjects(notebookId, includeDeleted: false);

        var layout = new PageLayoutEngine();
        bool usePageLocal = doc.CanvasMode == CanvasMode.FixedPages;
        if (usePageLocal)
        {
            layout.UpdateLayout(pages, doc.ScrollDirection);
        }

        var pageByIndex = new Dictionary<int, PageModel>(pages.Count);
        var strokesByPage = new Dictionary<int, List<Stroke>>(pages.Count);
        var objectsByPage = new Dictionary<int, List<CanvasObject>>(pages.Count);
        for (int i = 0; i < pages.Count; i++)
        {
            int idx = pages[i].PageIndex;
            pageByIndex[idx] = pages[i];
            strokesByPage[idx] = new List<Stroke>();
            objectsByPage[idx] = new List<CanvasObject>();
        }

        int fallbackPageIdx = pages[0].PageIndex;
        foreach (var s in allStrokes)
        {
            if (s.IsDeleted) continue;
            if (!strokesByPage.TryGetValue(s.PageIndex, out var list))
                list = strokesByPage[fallbackPageIdx];
            list.Add(s);
        }

        foreach (var o in allObjects)
        {
            if (o.IsDeleted) continue;
            if (!objectsByPage.TryGetValue(o.PageIndex, out var list))
                list = objectsByPage[fallbackPageIdx];
            list.Add(o);
        }

        var warnings = new List<string>();
        var assets = new Dictionary<string, (UnotesAssetEntry Entry, byte[] Bytes)>(StringComparer.OrdinalIgnoreCase);

        string? RegisterAsset(string? filePath, string defaultExt)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            if (!File.Exists(filePath))
            {
                warnings.Add($"Missing linked asset file skipped: {Path.GetFileName(filePath)}");
                return null;
            }

            byte[] bytes = File.ReadAllBytes(filePath);
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!assets.ContainsKey(hash))
            {
                string ext = NormalizeExtension(Path.GetExtension(filePath), defaultExt);
                string relPath = $"assets/{hash}{ext}";
                assets[hash] = (new UnotesAssetEntry
                {
                    Path = relPath,
                    Extension = ext,
                    MimeType = GuessMimeType(ext),
                    ByteLength = bytes.LongLength
                }, bytes);
            }
            return hash;
        }

        string? notebookPdfAssetId = RegisterAsset(doc.PdfPath, ".pdf");

        var manifest = new UnotesManifest
        {
            FormatVersion = UnotesPackageConstants.CurrentFormatVersion,
            MinReaderVersion = UnotesPackageConstants.CurrentFormatVersion,
            AppVersion = GetAppVersionString(),
            ExportedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Notebook = new UnotesNotebookDto
            {
                Title = doc.Title,
                CoverColorArgb = doc.CoverColorArgb,
                CoverStyle = doc.CoverStyle.ToString(),
                PaperTemplate = doc.PaperTemplate.ToString(),
                PaperColor = doc.PaperColor.ToString(),
                PageSize = doc.PageSize.ToString(),
                IsLandscape = doc.IsLandscape,
                CanvasMode = doc.CanvasMode.ToString(),
                ScrollDirection = doc.ScrollDirection.ToString(),
                IsFavorite = doc.IsFavorite,
                PdfAssetId = notebookPdfAssetId,
                CreatedAtUtcMs = doc.CreatedAtUtcMs,
                UpdatedAtUtcMs = doc.UpdatedAtUtcMs
            }
        };

        var pagePayloads = new List<(string JsonPath, byte[] JsonBytes, string? InkPath, byte[]? InkBytes)>(pages.Count);
        int totalStrokeCount = 0;
        int totalObjectCount = 0;

        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var pageRect = usePageLocal ? layout.GetPageRect(page.PageIndex) : new RectD(0, 0, page.EffectiveWidth, page.EffectiveHeight);
            double originOffsetX = usePageLocal ? pageRect.MinX : 0.0;
            double originOffsetY = usePageLocal ? pageRect.MinY : 0.0;

            string pageIdStr = page.PageId.ToString("D");
            string jsonPath = $"pages/{pageIdStr}.json";
            string? inkPath = null;

            var pageStrokes = strokesByPage[page.PageIndex];
            var pageObjects = objectsByPage[page.PageIndex];

            var strokeHeaders = new List<UnotesStrokeHeaderDto>(pageStrokes.Count);
            foreach (var s in pageStrokes)
            {
                strokeHeaders.Add(new UnotesStrokeHeaderDto
                {
                    Id = s.Id.ToString("D"),
                    Tool = s.Tool.ToString(),
                    ColorArgb = s.ColorArgb,
                    FillColorArgb = s.FillColorArgb,
                    BaseWidth = s.BaseWidth,
                    TipSharpness = s.TipSharpness,
                    OriginX = s.OriginX - originOffsetX,
                    OriginY = s.OriginY - originOffsetY,
                    ZOrder = s.ZOrder,
                    IsGeometricShape = s.IsGeometricShape,
                    UpdatedAtUtcMs = s.UpdatedAtUtcMs,
                    PointCount = s.Points.Length
                });
            }

            byte[]? inkBytes = null;
            if (pageStrokes.Count > 0)
            {
                inkPath = $"pages/{pageIdStr}.ink";
                inkBytes = UnotesInkCodec.EncodePageStrokes(pageStrokes, inkOptions);
                totalStrokeCount += pageStrokes.Count;
            }

            var objDtos = new List<UnotesCanvasObjectDto>(pageObjects.Count);
            foreach (var o in pageObjects)
            {
                string? imageAssetId = o.Kind == CanvasObjectKind.Image
                    ? RegisterAsset(o.AssetPath, ".png")
                    : null;

                List<double[]>? localHighlights = null;
                if (o.HighlightRects.Count > 0)
                {
                    localHighlights = new List<double[]>(o.HighlightRects.Count);
                    foreach (var r in o.HighlightRects)
                    {
                        localHighlights.Add([
                            r.MinX - originOffsetX,
                            r.MinY - originOffsetY,
                            r.MaxX - originOffsetX,
                            r.MaxY - originOffsetY
                        ]);
                    }
                }

                objDtos.Add(new UnotesCanvasObjectDto
                {
                    Id = o.Id.ToString("D"),
                    Kind = o.Kind.ToString(),
                    X = o.WorldRect.MinX - originOffsetX,
                    Y = o.WorldRect.MinY - originOffsetY,
                    Width = o.WorldRect.Width,
                    Height = o.WorldRect.Height,
                    RotationDegrees = o.RotationDegrees,
                    ZOrder = o.ZOrder,
                    UpdatedAtUtcMs = o.UpdatedAtUtcMs,
                    AssetId = imageAssetId,
                    CropLeft = o.CropLeft,
                    CropTop = o.CropTop,
                    CropRight = o.CropRight,
                    CropBottom = o.CropBottom,
                    Text = o.Text,
                    FontFamily = o.FontFamily,
                    FontSize = o.FontSize,
                    TextColorArgb = o.TextColorArgb,
                    BackgroundColorArgb = o.BackgroundColorArgb,
                    BorderColorArgb = o.BorderColorArgb,
                    FillColorArgb = o.FillColorArgb,
                    IsRevealed = o.IsRevealed,
                    HighlightRects = localHighlights
                });
                totalObjectCount++;
            }

            string? pagePdfAssetId = RegisterAsset(page.PdfSourcePath, ".pdf");

            var pageDto = new UnotesPageDto
            {
                PageId = pageIdStr,
                PageIndex = i, // Normalize sequential page index 0..N-1
                Width = page.Width,
                Height = page.Height,
                PaperTemplate = page.Template.ToString(),
                PaperColor = page.PaperColor.ToString(),
                RotationDegrees = page.RotationDegrees,
                IsBookmarked = page.IsBookmarked,
                PdfAssetId = pagePdfAssetId,
                PdfPageIndex = page.PdfPageIndex,
                CoordinateSpace = usePageLocal
                    ? UnotesPackageConstants.CoordinateSpacePageLocal
                    : UnotesPackageConstants.CoordinateSpaceWorld,
                Strokes = strokeHeaders,
                Objects = objDtos
            };

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(pageDto, JsonOptions);
            pagePayloads.Add((jsonPath, jsonBytes, inkPath, inkBytes));

            manifest.Pages.Add(new UnotesPageRefDto
            {
                PageId = pageIdStr,
                PageIndex = i,
                JsonPath = jsonPath,
                InkPath = inkPath
            });
        }

        foreach (var (hash, pair) in assets)
        {
            manifest.Assets[hash] = pair.Entry;
        }

        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);

        // Write atomically via temp file in destination directory, then move/replace.
        string fullOutputPath = Path.GetFullPath(outputPath);
        string? outDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string tempPath = Path.Combine(
            outDir ?? Path.GetTempPath(),
            $".unotes-export-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                // Entry #1 MUST be uncompressed `mimetype` with exact UTF-8 bytes (no trailing newline).
                WriteEntry(zip, UnotesPackageConstants.MimeTypeEntryName,
                    Encoding.UTF8.GetBytes(UnotesPackageConstants.MimeTypeValue),
                    CompressionLevel.NoCompression);

                WriteEntry(zip, UnotesPackageConstants.ManifestEntryName, manifestBytes, CompressionLevel.Optimal);

                foreach (var (jsonPath, jsonBytes, inkPath, inkBytes) in pagePayloads)
                {
                    WriteEntry(zip, jsonPath, jsonBytes, CompressionLevel.Optimal);
                    if (inkPath != null && inkBytes != null)
                    {
                        WriteEntry(zip, inkPath, inkBytes, CompressionLevel.Optimal);
                    }
                }

                // Assets are already compressed (PNG/JPEG/WebP/PDF) -> store uncompressed to avoid wasted CPU.
                foreach (var (_, pair) in assets)
                {
                    WriteEntry(zip, pair.Entry.Path, pair.Bytes, CompressionLevel.NoCompression);
                }
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }

        long finalSize = new FileInfo(fullOutputPath).Length;
        return new UnotesExportResult(
            fullOutputPath,
            pages.Count,
            totalStrokeCount,
            totalObjectCount,
            assets.Count,
            finalSize,
            warnings);
    }

    public static UnotesImportResult ImportNotebook(
        SqliteStore store,
        string inputPath,
        Guid? targetFolderId = null,
        UnotesImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            throw new UnotesPackageException("The selected .unotes file could not be found.");

        var opts = options ?? new UnotesImportOptions();
        var warnings = new List<string>();
        long totalDecompressed = 0;

        using var fs = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException ex)
        {
            throw new UnotesPackageException("This file is not a valid .unotes archive.", ex);
        }

        using (zip)
        {
            if (zip.Entries.Count > opts.MaxEntryCount)
                throw new UnotesPackageException("This .unotes archive exceeds the maximum allowed entry count.");

            // Security: Validate every archive entry path up front (Zip-Slip protection).
            var entryMap = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                string normalized = ValidateAndNormalizeZipPath(entry.FullName);
                // Skip directory entries
                if (normalized.EndsWith('/')) continue;
                entryMap[normalized] = entry;
            }

            if (!entryMap.TryGetValue(UnotesPackageConstants.ManifestEntryName, out var manifestEntry))
                throw new UnotesPackageException("This .unotes file is missing manifest.json.");

            byte[] manifestBytes = ReadEntryBounded(manifestEntry, opts.MaxJsonEntryBytes, opts.MaxTotalDecompressedBytes, ref totalDecompressed);
            UnotesManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<UnotesManifest>(manifestBytes, JsonOptions)
                    ?? throw new UnotesPackageException("manifest.json is empty.");
            }
            catch (JsonException ex)
            {
                throw new UnotesPackageException("manifest.json could not be parsed.", ex);
            }

            if (manifest.MinReaderVersion > UnotesPackageConstants.SupportedFormatVersion)
            {
                throw new UnotesPackageException("This .unotes file requires a newer version of uNotes.");
            }

            // Ingest content-addressed assets (images and PDFs) into <db_dir>/assets/<sha256><ext>.
            var storedAssetPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (manifest.Assets != null)
            {
                foreach (var (assetId, assetInfo) in manifest.Assets)
                {
                    if (assetInfo == null || string.IsNullOrWhiteSpace(assetInfo.Path))
                        continue;

                    string normAssetPath = ValidateAndNormalizeZipPath(assetInfo.Path);
                    if (!entryMap.TryGetValue(normAssetPath, out var assetEntry))
                    {
                        warnings.Add($"Referenced asset '{assetId}' was missing from archive.");
                        continue;
                    }

                    byte[] assetBytes = ReadEntryBounded(assetEntry, opts.MaxSingleEntryBytes, opts.MaxTotalDecompressedBytes, ref totalDecompressed);
                    string ext = NormalizeExtension(
                        !string.IsNullOrWhiteSpace(assetInfo.Extension) ? assetInfo.Extension : Path.GetExtension(normAssetPath),
                        ".bin");
                    string storedPath = store.StoreAssetBytes(assetBytes, ext);
                    storedAssetPaths[assetId] = storedPath;
                }
            }

            string? ResolveAsset(string? assetId) =>
                !string.IsNullOrWhiteSpace(assetId) && storedAssetPaths.TryGetValue(assetId, out var p) ? p : null;

            var nbDto = manifest.Notebook ?? new UnotesNotebookDto();
            var canvasMode = UnotesEnumParsing.ParseOrDefault(nbDto.CanvasMode, CanvasMode.FixedPages);
            var scrollDirection = UnotesEnumParsing.ParseOrDefault(nbDto.ScrollDirection, ScrollDirection.Vertical);
            var defaultTemplate = UnotesEnumParsing.ParseOrDefault(nbDto.PaperTemplate, PaperTemplate.Ruled);
            var defaultPaperColor = UnotesEnumParsing.ParseOrDefault(nbDto.PaperColor, PaperColor.White);
            var pageSize = UnotesEnumParsing.ParseOrDefault(nbDto.PageSize, PageSize.A4);
            var coverStyle = UnotesEnumParsing.ParseOrDefault(nbDto.CoverStyle, NotebookCoverStyle.Minimal);

            // Always assign fresh GUIDs so importing the same .unotes file twice never collides.
            var newNotebookId = Guid.NewGuid();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var doc = new DocumentModel
            {
                Id = newNotebookId,
                Title = string.IsNullOrWhiteSpace(nbDto.Title) ? "Imported Notebook" : nbDto.Title,
                FolderId = targetFolderId,
                CoverColorArgb = nbDto.CoverColorArgb != 0 ? nbDto.CoverColorArgb : 0xFF2563EB,
                CoverStyle = coverStyle,
                PaperTemplate = defaultTemplate,
                PaperColor = defaultPaperColor,
                PageSize = pageSize,
                IsLandscape = nbDto.IsLandscape,
                CanvasMode = canvasMode,
                ScrollDirection = scrollDirection,
                IsFavorite = nbDto.IsFavorite,
                PdfPath = ResolveAsset(nbDto.PdfAssetId),
                CreatedAtUtcMs = nbDto.CreatedAtUtcMs > 0 ? nbDto.CreatedAtUtcMs : now,
                UpdatedAtUtcMs = nbDto.UpdatedAtUtcMs > 0 ? nbDto.UpdatedAtUtcMs : now
            };

            // Read all page DTOs and decoded ink streams first so we can compute exact PageLayoutEngine world rects.
            var loadedPages = new List<(PageModel Page, UnotesPageDto Dto, StrokePoint[]?[]? DecodedInk)>();
            var pageRefs = (manifest.Pages ?? new List<UnotesPageRefDto>())
                .OrderBy(p => p.PageIndex)
                .ToList();

            for (int i = 0; i < pageRefs.Count; i++)
            {
                var pref = pageRefs[i];
                if (string.IsNullOrWhiteSpace(pref.JsonPath))
                {
                    warnings.Add($"Page {i} has empty jsonPath; skipped.");
                    continue;
                }

                string normJsonPath = ValidateAndNormalizeZipPath(pref.JsonPath);
                if (!entryMap.TryGetValue(normJsonPath, out var pageJsonEntry))
                {
                    warnings.Add($"Page entry '{normJsonPath}' missing from archive; skipped.");
                    continue;
                }

                byte[] pageJsonBytes = ReadEntryBounded(pageJsonEntry, opts.MaxJsonEntryBytes, opts.MaxTotalDecompressedBytes, ref totalDecompressed);
                UnotesPageDto? pageDto;
                try
                {
                    pageDto = JsonSerializer.Deserialize<UnotesPageDto>(pageJsonBytes, JsonOptions);
                }
                catch (JsonException ex)
                {
                    warnings.Add($"Page '{normJsonPath}' JSON malformed ({ex.Message}); skipped.");
                    continue;
                }
                if (pageDto == null) continue;

                StrokePoint[]?[]? decodedInk = null;
                if (!string.IsNullOrWhiteSpace(pref.InkPath))
                {
                    string normInkPath = ValidateAndNormalizeZipPath(pref.InkPath);
                    if (entryMap.TryGetValue(normInkPath, out var inkEntry))
                    {
                        byte[] inkBytes = ReadEntryBounded(inkEntry, opts.MaxSingleEntryBytes, opts.MaxTotalDecompressedBytes, ref totalDecompressed);
                        var decoded = UnotesInkCodec.DecodePageStrokes(inkBytes);
                        decodedInk = decoded.Strokes;
                        warnings.AddRange(decoded.Warnings);
                    }
                    else
                    {
                        warnings.Add($"Ink entry '{normInkPath}' missing for page {i}.");
                    }
                }

                int seqIdx = loadedPages.Count;
                var pageModel = new PageModel
                {
                    PageId = Guid.NewGuid(),
                    NotebookId = newNotebookId,
                    PageIndex = seqIdx,
                    Width = pageDto.Width > 10.0 ? pageDto.Width : 794.0,
                    Height = pageDto.Height > 10.0 ? pageDto.Height : 1123.0,
                    Template = UnotesEnumParsing.ParseOrDefault(pageDto.PaperTemplate, defaultTemplate),
                    PaperColor = UnotesEnumParsing.ParseOrDefault(pageDto.PaperColor, defaultPaperColor),
                    RotationDegrees = NormalizeRotation(pageDto.RotationDegrees),
                    IsBookmarked = pageDto.IsBookmarked,
                    PdfSourcePath = ResolveAsset(pageDto.PdfAssetId),
                    PdfPageIndex = pageDto.PdfPageIndex
                };

                doc.Pages.Add(pageModel);
                loadedPages.Add((pageModel, pageDto, decodedInk));
            }

            if (doc.Pages.Count == 0)
            {
                var (w, h) = doc.ToNotebookModel().GetDefaultPageDimensions();
                doc.Pages.Add(new PageModel
                {
                    PageId = Guid.NewGuid(),
                    NotebookId = newNotebookId,
                    PageIndex = 0,
                    Width = w,
                    Height = h,
                    Template = defaultTemplate,
                    PaperColor = defaultPaperColor
                });
            }

            var layout = new PageLayoutEngine();
            if (doc.CanvasMode == CanvasMode.FixedPages)
            {
                layout.UpdateLayout(doc.Pages, doc.ScrollDirection);
            }

            var importedStrokes = new List<(Stroke Stroke, Guid PageId)>();
            var importedObjects = new List<CanvasObject>();

            foreach (var (pageModel, pageDto, decodedInk) in loadedPages)
            {
                bool isPageLocal = doc.CanvasMode == CanvasMode.FixedPages &&
                    !string.Equals(pageDto.CoordinateSpace, UnotesPackageConstants.CoordinateSpaceWorld, StringComparison.OrdinalIgnoreCase);

                var pageRect = isPageLocal ? layout.GetPageRect(pageModel.PageIndex) : new RectD(0, 0, pageModel.EffectiveWidth, pageModel.EffectiveHeight);
                double worldOffsetX = isPageLocal ? pageRect.MinX : 0.0;
                double worldOffsetY = isPageLocal ? pageRect.MinY : 0.0;

                if (pageDto.Strokes != null && decodedInk != null)
                {
                    int count = Math.Min(pageDto.Strokes.Count, decodedInk.Length);
                    if (pageDto.Strokes.Count != decodedInk.Length)
                    {
                        warnings.Add($"Page {pageModel.PageIndex}: stroke header count ({pageDto.Strokes.Count}) differs from ink stream count ({decodedInk.Length}).");
                    }

                    for (int s = 0; s < count; s++)
                    {
                        var pts = decodedInk[s];
                        if (pts == null) continue; // Corrupted stroke already warned and skipped.

                        var hdr = pageDto.Strokes[s];
                        var tool = UnotesEnumParsing.ParseOrDefault(hdr.Tool, StrokeTool.FountainPen);
                        var stroke = new Stroke(
                            id: Guid.NewGuid(),
                            pageIndex: pageModel.PageIndex,
                            tool: tool,
                            colorArgb: hdr.ColorArgb,
                            baseWidth: hdr.BaseWidth > 0f ? hdr.BaseWidth : 2.5f,
                            tipSharpness: hdr.TipSharpness,
                            originX: hdr.OriginX + worldOffsetX,
                            originY: hdr.OriginY + worldOffsetY,
                            points: pts,
                            zOrder: hdr.ZOrder,
                            isDeleted: false,
                            fillColorArgb: hdr.FillColorArgb,
                            isGeometricShape: hdr.IsGeometricShape)
                        {
                            UpdatedAtUtcMs = hdr.UpdatedAtUtcMs > 0 ? hdr.UpdatedAtUtcMs : now
                        };

                        importedStrokes.Add((stroke, pageModel.PageId));
                    }
                }

                if (pageDto.Objects != null)
                {
                    foreach (var od in pageDto.Objects)
                    {
                        var kind = UnotesEnumParsing.ParseOrDefault(od.Kind, CanvasObjectKind.TextBox);
                        var worldRect = new RectD(od.X + worldOffsetX, od.Y + worldOffsetY, od.Width, od.Height);
                        var highlights = new List<RectD>();
                        if (od.HighlightRects != null)
                        {
                            foreach (var arr in od.HighlightRects)
                            {
                                if (arr is { Length: >= 4 })
                                {
                                    highlights.Add(RectD.FromMinMax(
                                        arr[0] + worldOffsetX,
                                        arr[1] + worldOffsetY,
                                        arr[2] + worldOffsetX,
                                        arr[3] + worldOffsetY));
                                }
                            }
                        }

                        var obj = new CanvasObject
                        {
                            Id = Guid.NewGuid(),
                            PageIndex = pageModel.PageIndex,
                            PageId = pageModel.PageId,
                            Kind = kind,
                            WorldRect = worldRect,
                            RotationDegrees = od.RotationDegrees,
                            ZOrder = od.ZOrder,
                            IsDeleted = false,
                            UpdatedAtUtcMs = od.UpdatedAtUtcMs > 0 ? od.UpdatedAtUtcMs : now,
                            AssetPath = kind == CanvasObjectKind.Image ? ResolveAsset(od.AssetId) : null,
                            CropLeft = od.CropLeft,
                            CropTop = od.CropTop,
                            CropRight = od.CropRight,
                            CropBottom = od.CropBottom,
                            Text = od.Text ?? string.Empty,
                            FontFamily = string.IsNullOrWhiteSpace(od.FontFamily) ? "Segoe UI" : od.FontFamily,
                            FontSize = od.FontSize > 0f ? od.FontSize : 16.0f,
                            TextColorArgb = od.TextColorArgb,
                            BackgroundColorArgb = od.BackgroundColorArgb,
                            BorderColorArgb = od.BorderColorArgb,
                            FillColorArgb = od.FillColorArgb,
                            IsRevealed = od.IsRevealed,
                            HighlightRects = highlights
                        };
                        importedObjects.Add(obj);
                    }
                }
            }

            // Commit notebook, pages, strokes, and canvas objects atomically in a single SQLite transaction.
            store.ExecuteInTransaction(() =>
            {
                store.UpsertDocument(doc);
                foreach (var (stroke, pageId) in importedStrokes)
                {
                    store.UpsertStroke(doc.Id, stroke, pageId);
                }
                foreach (var obj in importedObjects)
                {
                    store.UpsertCanvasObject(doc.Id, obj);
                }
            });

            return new UnotesImportResult(
                doc.ToNotebookModel(),
                doc.Pages.Count,
                importedStrokes.Count,
                importedObjects.Count,
                storedAssetPaths.Count,
                warnings);
        }
    }

    private static void WriteEntry(ZipArchive zip, string entryName, byte[] bytes, CompressionLevel level)
    {
        var entry = zip.CreateEntry(entryName, level);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static byte[] ReadEntryBounded(
        ZipArchiveEntry entry,
        long maxEntryBytes,
        long maxTotalBytes,
        ref long totalDecompressed)
    {
        if (entry.Length > maxEntryBytes)
            throw new UnotesPackageException($"Archive entry '{entry.FullName}' exceeds maximum allowed size.");

        using var src = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        long entryRead = 0;

        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            entryRead += read;
            totalDecompressed += read;
            if (entryRead > maxEntryBytes || totalDecompressed > maxTotalBytes)
            {
                throw new UnotesPackageException("This .unotes archive exceeds the maximum allowed decompressed size.");
            }
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    internal static string ValidateAndNormalizeZipPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.IndexOf('\0') >= 0)
            throw new UnotesPackageException("Archive contains an invalid entry path.");

        string normalized = rawPath.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            throw new UnotesPackageException($"Archive contains an unsafe rooted path: '{rawPath}'.");

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == ".." || seg == ".")
                throw new UnotesPackageException($"Archive contains an unsafe traversal path: '{rawPath}'.");
        }

        return normalized;
    }

    private static int NormalizeRotation(int degrees)
    {
        int mod = ((degrees % 360) + 360) % 360;
        return mod is 0 or 90 or 180 or 270 ? mod : 0;
    }

    private static string NormalizeExtension(string? ext, string fallback)
    {
        if (string.IsNullOrWhiteSpace(ext)) return fallback;
        string trimmed = ext.Trim().ToLowerInvariant();
        if (!trimmed.StartsWith('.')) trimmed = "." + trimmed;
        if (trimmed.Length > 12) return fallback;
        for (int i = 1; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                return fallback;
        }
        return trimmed.Length > 1 ? trimmed : fallback;
    }

    private static string GuessMimeType(string ext) => ext.ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        _ => "application/octet-stream"
    };

    private static string GetAppVersionString()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
    }
}
