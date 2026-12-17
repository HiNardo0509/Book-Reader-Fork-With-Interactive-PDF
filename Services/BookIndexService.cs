using BookViewer.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BookViewer.Services
{
    public class BookIndexEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime IndexedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public class BookIndexService
    {
        private const string BaseUrl = "https://isolution.oupchina.com.hk";

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly HttpClient _httpClient;
        private readonly DecryptionService _decryptionService = new();
        private readonly SemaphoreSlim _fileLock = new(1, 1);

        public event EventHandler<string>? OnStatus;
        public event EventHandler<BookIndexEntry>? OnBookIndexed;

        public string IndexFilePath { get; }

        public BookIndexService()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (sender, cert, chain, sslPolicyErrors) => true
            };
            _httpClient = new HttpClient(handler);
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "BookViewer/1.0");

            var rootDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "BookViewer");
            Directory.CreateDirectory(rootDir);
            IndexFilePath = Path.Combine(rootDir, "book_index.json");
        }

        /// <summary>
        /// Downloads only the base zip for a book, reads &amp; decrypts book.xml,
        /// and stores its Id and Name in book_index.json.
        /// </summary>
        public async Task<BookIndexEntry?> IndexBookAsync(int bookNumber, CancellationToken ct = default)
        {
            var urlPatterns = new[]
            {
                $"ebook_distribute/V3_otf/{bookNumber}/P02/book_{bookNumber}_P02.zip",
                $"ebook_distribute/V3_otf/{bookNumber}/book_{bookNumber}.zip",
            };

            var tempZip = Path.Combine(
                Path.GetTempPath(),
                $"idx_book_{bookNumber}_{Guid.NewGuid():N}.zip");

            try
            {
                foreach (var pattern in urlPatterns)
                {
                    ct.ThrowIfCancellationRequested();

                    var url = $"{BaseUrl}/{pattern}";
                    OnStatus?.Invoke(this, $"Checking book_{bookNumber}...");

                    if (!await DownloadFileAsync(url, tempZip, ct))
                        continue;

                    var info = new FileInfo(tempZip);
                    if (info.Length < 1000 || !await VerifyZipAsync(tempZip, ct))
                    {
                        TryDelete(tempZip);
                        continue;
                    }

                    // Extract only book.xml from the base zip
                    string? rawBookXml = await ReadBookXmlFromZipAsync(tempZip, ct);
                    TryDelete(tempZip);

                    if (string.IsNullOrWhiteSpace(rawBookXml))
                    {
                        OnStatus?.Invoke(this, $"book_{bookNumber}: book.xml not found in base zip");
                        return null;
                    }

                    // Decrypt book.xml using the book UID key
                    string xmlContent = _decryptionService.IsEncrypted(rawBookXml)
                        ? _decryptionService.DecryptBookFile(rawBookXml, bookNumber.ToString())
                        : rawBookXml;

                    // Parse Id + Title with existing BookData model
                    var data = new BookData();
                    data.LoadFromXml(xmlContent, "");

                    var id = string.IsNullOrWhiteSpace(data.BookId)
                        ? bookNumber.ToString()
                        : data.BookId.Trim();
                    var name = string.IsNullOrWhiteSpace(data.Title)
                        ? $"book_{id}"
                        : data.Title.Trim();

                    var entry = new BookIndexEntry
                    {
                        Id = id,
                        Name = name,
                        IndexedAtUtc = DateTime.UtcNow
                    };

                    await UpsertEntryAsync(entry, ct);

                    OnStatus?.Invoke(this, $"Indexed #{entry.Id} — {entry.Name}");
                    OnBookIndexed?.Invoke(this, entry);
                    return entry;
                }

                OnStatus?.Invoke(this, $"book_{bookNumber}: not found on server");
                return null;
            }
            catch (OperationCanceledException)
            {
                OnStatus?.Invoke(this, $"Indexing cancelled at book_{bookNumber}");
                return null;
            }
            catch (Exception ex)
            {
                OnStatus?.Invoke(this, $"book_{bookNumber} error: {ex.Message}");
                return null;
            }
            finally
            {
                TryDelete(tempZip);
            }
        }

        /// <summary>
        /// Indexes a range of book numbers sequentially and returns newly indexed entries.
        /// </summary>
        public async Task<List<BookIndexEntry>> IndexRangeAsync(
            int startBookNumber,
            int endBookNumber,
            bool skipExisting = true,
            CancellationToken ct = default)
        {
            var existing = skipExisting
                ? (await LoadIndexAsync(ct)).Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var added = new List<BookIndexEntry>();
            int total = endBookNumber - startBookNumber + 1;

            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();

                int bookNum = startBookNumber + i;
                if (skipExisting && existing.Contains(bookNum.ToString()))
                {
                    OnStatus?.Invoke(this, $"[{i + 1}/{total}] Skipping book_{bookNum} (already indexed)");
                    continue;
                }

                OnStatus?.Invoke(this, $"[{i + 1}/{total}] Indexing book_{bookNum}...");
                var entry = await IndexBookAsync(bookNum, ct);
                if (entry != null)
                {
                    added.Add(entry);
                    existing.Add(entry.Id);
                }
            }

            return added;
        }

        /// <summary>
        /// Loads all indexed books from book_index.json.
        /// </summary>
        public async Task<List<BookIndexEntry>> LoadIndexAsync(CancellationToken ct = default)
        {
            await _fileLock.WaitAsync(ct);
            try
            {
                if (!File.Exists(IndexFilePath))
                    return new List<BookIndexEntry>();

                var json = await File.ReadAllTextAsync(IndexFilePath, ct);
                if (string.IsNullOrWhiteSpace(json))
                    return new List<BookIndexEntry>();

                return JsonSerializer.Deserialize<List<BookIndexEntry>>(json, _jsonOptions)
                       ?? new List<BookIndexEntry>();
            }
            catch
            {
                return new List<BookIndexEntry>();
            }
            finally
            {
                _fileLock.Release();
            }
        }

        /// <summary>
        /// Looks up a single indexed book by ID.
        /// </summary>
        public async Task<BookIndexEntry?> GetByIdAsync(string id, CancellationToken ct = default)
        {
            var list = await LoadIndexAsync(ct);
            return list.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Searches the index by ID or book name.
        /// </summary>
        public async Task<List<BookIndexEntry>> SearchAsync(string query, CancellationToken ct = default)
        {
            var list = await LoadIndexAsync(ct);
            if (string.IsNullOrWhiteSpace(query))
                return list;

            query = query.Trim();
            return list.Where(e =>
                    e.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private async Task UpsertEntryAsync(BookIndexEntry entry, CancellationToken ct)
        {
            await _fileLock.WaitAsync(ct);
            try
            {
                List<BookIndexEntry> list;
                if (File.Exists(IndexFilePath))
                {
                    var existingJson = await File.ReadAllTextAsync(IndexFilePath, ct);
                    list = string.IsNullOrWhiteSpace(existingJson)
                        ? new List<BookIndexEntry>()
                        : (JsonSerializer.Deserialize<List<BookIndexEntry>>(existingJson, _jsonOptions) ?? new List<BookIndexEntry>());
                }
                else
                {
                    list = new List<BookIndexEntry>();
                }

                list.RemoveAll(e => string.Equals(e.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
                list.Add(entry);

                list.Sort((a, b) =>
                {
                    bool an = int.TryParse(a.Id, out int ai);
                    bool bn = int.TryParse(b.Id, out int bi);
                    if (an && bn) return ai.CompareTo(bi);
                    if (an) return -1;
                    if (bn) return 1;
                    return string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
                });

                var json = JsonSerializer.Serialize(list, _jsonOptions);
                await File.WriteAllTextAsync(IndexFilePath, json, ct);
            }
            finally
            {
                _fileLock.Release();
            }
        }

        private static async Task<string?> ReadBookXmlFromZipAsync(string zipPath, CancellationToken ct)
        {
            using var zip = ZipFile.OpenRead(zipPath);

            var entry = zip.Entries.FirstOrDefault(e =>
                            string.Equals(Path.GetFileName(e.FullName), "book.xml", StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                return null;

            await using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(ct);
        }

        private async Task<bool> DownloadFileAsync(string url, string savePath, CancellationToken ct)
        {
            try
            {
                using var response = await _httpClient.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode)
                    return false;

                var content = await response.Content.ReadAsByteArrayAsync(ct);
                await File.WriteAllBytesAsync(savePath, content, ct);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static async Task<bool> VerifyZipAsync(string filePath, CancellationToken ct)
        {
            try
            {
                var buffer = new byte[4];
                await using var fs = File.OpenRead(filePath);
                int read = await fs.ReadAsync(buffer, 0, 4, ct);
                return read >= 2 && buffer[0] == 0x50 && buffer[1] == 0x4B;
            }
            catch
            {
                return false;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }
}
