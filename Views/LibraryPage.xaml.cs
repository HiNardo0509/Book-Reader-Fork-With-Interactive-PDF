using BookViewer.Models;
using BookViewer.Services;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Storage;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace BookViewer.Views
{
    public partial class LibraryPage : ContentPage
    {
        private const string LastOpenedBookFolderKey = "LastOpenedBookFolder";

        public class LibraryBook : INotifyPropertyChanged
        {
            private bool _isSelected;
            private bool _isSelectionMode;
            private ImageSource _coverImageSource;

            public event PropertyChangedEventHandler? PropertyChanged;

            public string FolderPath { get; set; } = "";
            public string BookId { get; set; } = "";
            public string Title { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public string BookIdLabel { get; set; } = "";
            public BookData Data { get; set; }

            public ImageSource CoverImageSource
            {
                get => _coverImageSource;
                set
                {
                    if (_coverImageSource != value)
                    {
                        _coverImageSource = value;
                        OnPropertyChanged();
                    }
                }
            }

            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected != value)
                    {
                        _isSelected = value;
                        OnPropertyChanged();
                        OnPropertyChanged(nameof(SelectionBadgeText));
                        OnPropertyChanged(nameof(SelectionBadgeColor));
                        OnPropertyChanged(nameof(SelectionBorderColor));
                    }
                }
            }

            public bool IsSelectionMode
            {
                get => _isSelectionMode;
                set
                {
                    if (_isSelectionMode != value)
                    {
                        _isSelectionMode = value;
                        OnPropertyChanged();
                        OnPropertyChanged(nameof(IsSelectionBadgeVisible));
                        OnPropertyChanged(nameof(SelectionBorderColor));
                    }
                }
            }

            public bool IsSelectionBadgeVisible => IsSelectionMode || IsSelected;

            public string SelectionBadgeText => IsSelected ? "✓" : "○";

            public Color SelectionBadgeColor => IsSelected
                ? GetTerracottaColor()
                : Color.FromArgb("#88000000");

            public Color SelectionBorderColor => IsSelected
                ? GetTerracottaColor()
                : GetHairlineColor();

            private static Color GetTerracottaColor()
            {
                bool dark = Application.Current?.RequestedTheme == AppTheme.Dark;
                return dark ? Color.FromArgb("#E87A54") : Color.FromArgb("#C85A32");
            }

            private static Color GetHairlineColor()
            {
                bool dark = Application.Current?.RequestedTheme == AppTheme.Dark;
                return dark ? Color.FromArgb("#323640") : Color.FromArgb("#E0D9CD");
            }

            private void OnPropertyChanged([CallerMemberName] string? name = null)
                => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        private readonly List<LibraryBook> _allBooks = new();
        private readonly List<LibraryBook> _books = new();
        private readonly HashSet<LibraryBook> _selectedBooks = new();
        private LibraryBook? _continueReadingBook;

        private bool _isSelectMode;
        private bool _isBusy;

        private LibraryBook _longPressedBook;
        private DateTime _longPressTime;

        public LibraryPage()
        {
            InitializeComponent();
            NavigationPage.SetHasNavigationBar(this, false);
            LoadBooks();
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            LoadBooks();
        }

        private static string GetBookPrefPrefix(string bookFolder)
        {
            var key = Path.GetFileName(bookFolder?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? "");
            return string.IsNullOrEmpty(key) ? "BookProgress_default" : $"BookProgress_{key}";
        }

        private void LoadBooks()
        {
            _allBooks.Clear();
            _selectedBooks.Clear();

            var documentsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var booksDir = Path.Combine(documentsPath, "BookViewer", "Books");

            if (!Directory.Exists(booksDir))
            {
                Directory.CreateDirectory(booksDir);
                ApplyFilter();
                UpdateContinueReadingCard();
                UpdateSelectionUi();
                return;
            }

            foreach (var dir in Directory.GetDirectories(booksDir))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith("temp_", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("resources", StringComparison.OrdinalIgnoreCase)) continue;

                var bookXmlPath = Path.Combine(dir, "book.xml");
                if (!File.Exists(bookXmlPath)) continue;

                try
                {
                    var content = File.ReadAllText(bookXmlPath);
                    var book = new LibraryBook { FolderPath = dir };

                    var data = new BookData();
                    data.LoadFromXml(content, dir);
                    book.Data = data;
                    book.BookId = data.BookId;
                    book.Title = string.IsNullOrEmpty(data.Title)
                        ? Path.GetFileName(dir)
                        : data.Title;
                    book.DisplayName = book.Title;
                    book.BookIdLabel = string.IsNullOrEmpty(book.BookId)
                        ? Path.GetFileName(dir)
                        : $"#{book.BookId}";

                    var cover = FindCoverImage(dir, book.BookId);
                    book.CoverImageSource = !string.IsNullOrEmpty(cover) && File.Exists(cover)
                        ? ImageSource.FromFile(cover)
                        : (ImageSource)"appicon.png";

                    book.IsSelectionMode = _isSelectMode;
                    _allBooks.Add(book);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error loading {dir}: {ex.Message}");
                }
            }

            _allBooks.Sort((a, b) =>
            {
                bool an = int.TryParse(a.BookId, out int ai);
                bool bn = int.TryParse(b.BookId, out int bi);
                if (an && bn) return ai.CompareTo(bi);
                if (an) return -1;
                if (bn) return 1;
                return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            if (BookCountBadge != null)
                BookCountBadge.Text = _allBooks.Count.ToString();

            UpdateContinueReadingCard();
            ApplyFilter();
            UpdateSelectionUi();
        }

        private void UpdateContinueReadingCard()
        {
            if (ContinueReadingCard == null) return;

            if (_allBooks.Count == 0)
            {
                _continueReadingBook = null;
                ContinueReadingCard.IsVisible = false;
                return;
            }

            var savedFolder = Preferences.Default.Get(LastOpenedBookFolderKey, "");
            _continueReadingBook = _allBooks.FirstOrDefault(b =>
                string.Equals(b.FolderPath, savedFolder, StringComparison.OrdinalIgnoreCase))
                ?? _allBooks.First();

            ContinueTitleLabel.Text = _continueReadingBook.DisplayName;

            var prefix = GetBookPrefPrefix(_continueReadingBook.FolderPath);
            int savedPageIndex = Preferences.Default.Get($"{prefix}_PageIndex", -1);
            int savedTotalPages = Preferences.Default.Get($"{prefix}_TotalPages", 0);

            if (savedPageIndex >= 0 && savedTotalPages > 0)
            {
                ContinueSubtitleLabel.Text = $"{_continueReadingBook.BookIdLabel}  •  Page {savedPageIndex + 1} of {savedTotalPages}";
            }
            else
            {
                int unitCount = _continueReadingBook.Data?.Units?.Count ?? 0;
                ContinueSubtitleLabel.Text = unitCount > 0
                    ? $"{_continueReadingBook.BookIdLabel}  •  {unitCount} Units"
                    : _continueReadingBook.BookIdLabel;
            }

            ContinueCoverImage.Source = _continueReadingBook.CoverImageSource;
            ContinueReadingCard.IsVisible = true;
        }

        private void ApplyFilter()
        {
            var query = SearchEntry?.Text?.Trim() ?? "";

            _books.Clear();

            if (string.IsNullOrEmpty(query))
            {
                _books.AddRange(_allBooks);
            }
            else
            {
                foreach (var b in _allBooks)
                {
                    if ((b.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (b.BookId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (Path.GetFileName(b.FolderPath)?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        _books.Add(b);
                    }
                }
            }

            BooksCollection.ItemsSource = null;
            BooksCollection.ItemsSource = _books;

            if (StatusLabel != null)
            {
                if (string.IsNullOrEmpty(query))
                    StatusLabel.Text = _allBooks.Count == 0 ? "No volumes installed" : $"{_allBooks.Count} volumes on shelf";
                else
                    StatusLabel.Text = $"Showing {_books.Count} of {_allBooks.Count} volumes";
            }
        }

        private void SetSelectMode(bool enabled)
        {
            _isSelectMode = enabled;

            if (!_isSelectMode)
            {
                foreach (var b in _allBooks)
                    b.IsSelected = false;
                _selectedBooks.Clear();
            }

            foreach (var b in _allBooks)
                b.IsSelectionMode = _isSelectMode;

            UpdateSelectionUi();
        }

        private void ToggleBookSelection(LibraryBook book)
        {
            if (book == null) return;

            if (_selectedBooks.Contains(book))
            {
                _selectedBooks.Remove(book);
                book.IsSelected = false;
            }
            else
            {
                _selectedBooks.Add(book);
                book.IsSelected = true;
            }

            UpdateSelectionUi();
        }

        private void UpdateSelectionUi()
        {
            if (TitleLabel != null)
                TitleLabel.Text = _isSelectMode ? $"Select ({_selectedBooks.Count})" : "My Bookshelf";

            if (SelectionActionBar != null)
                SelectionActionBar.IsVisible = _isSelectMode;

            if (SelectionCountLabel != null)
                SelectionCountLabel.Text = $"{_selectedBooks.Count} selected";

            bool hasSelection = _selectedBooks.Count > 0 && !_isBusy;
            if (ExportSelectedButton != null)
                ExportSelectedButton.IsEnabled = hasSelection;
            if (DeleteSelectedButton != null)
                DeleteSelectedButton.IsEnabled = hasSelection;
        }
        
        private async void OnMoreActionsClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;

            var selectLabel = _isSelectMode ? "Exit Select Mode" : "Select Multiple Books";
            var action = await DisplayActionSheet(
                "Bookshelf Actions",
                "Cancel",
                null,
                selectLabel,
                "Browse Book Index",
                "Batch Download Range",
                "Index Book Range",
                "Refresh Shelf");

            if (action == selectLabel)
                SetSelectMode(!_isSelectMode);
            else if (action == "Browse Book Index")
                await Navigation.PushAsync(new BookIndexPage());
            else if (action == "Batch Download Range")
                OnBatchDownloadClicked(sender, e);
            else if (action == "Index Book Range")
                OnIndexBooksClicked(sender, e);
            else if (action == "Refresh Shelf")
                OnRefreshClicked(sender, e);
        }
        
        private async void OnIndexBooksClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;
        
            var startInput = await DisplayPromptAsync(
                "Index Books", "Start book number:", "Next", "Cancel", "", -1, Keyboard.Numeric);
            if (!int.TryParse(startInput?.Trim(), out int startNum) || startNum <= 0)
                return;
        
            var endInput = await DisplayPromptAsync(
                "Index Books", $"End book number (start: {startNum}):", "Index", "Cancel", "", -1, Keyboard.Numeric);
            if (!int.TryParse(endInput?.Trim(), out int endNum) || endNum < startNum)
                return;
        
            _isBusy = true;
            var indexer = new BookIndexService();
            indexer.OnStatus += (s, msg) => Dispatcher.Dispatch(() => StatusLabel.Text = msg);
        
            try
            {
                var added = await indexer.IndexRangeAsync(startNum, endNum, skipExisting: true);
                await DisplayAlert(
                    "Indexer Complete",
                    $"Indexed {added.Count} new book(s).\n\nSaved to:\n{indexer.IndexFilePath}",
                    "OK");
            }
            finally
            {
                _isBusy = false;
            }
        }

        private void OnExitSelectModeClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;
            SetSelectMode(false);
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter();
        }

        private void OnClearSearchClicked(object sender, EventArgs e)
        {
            if (SearchEntry != null)
            {
                SearchEntry.Text = "";
                ApplyFilter();
            }
        }

        private string FindCoverImage(string dir, string bookId)
        {
            var candidates = new[]
            {
                Path.Combine(dir, $"{bookId}.png"),
                Path.Combine(dir, $"book_{bookId}.png"),
                Path.Combine(dir, "cover.png"),
                Path.Combine(dir, "cover.jpg"),
                Path.Combine(dir, "images", $"book_{bookId}.png"),
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        private async Task OpenBookAsync(LibraryBook book)
        {
            if (book == null) return;
            try
            {
                Preferences.Default.Set(LastOpenedBookFolderKey, book.FolderPath);
                var toc = new TocPage(book.FolderPath, book.Data);
                await Navigation.PushAsync(toc);
            }
            catch (Exception ex)
            {
                await DisplayAlert("Error", ex.Message, "OK");
            }
        }

        private async Task ResumeReadingAsync(LibraryBook book)
        {
            if (book == null) return;
            try
            {
                Preferences.Default.Set(LastOpenedBookFolderKey, book.FolderPath);

                var prefix = GetBookPrefPrefix(book.FolderPath);
                int savedPageIndex = Preferences.Default.Get($"{prefix}_PageIndex", -1);
                string savedSectionId = Preferences.Default.Get($"{prefix}_SectionId", "");
                int savedStep = Preferences.Default.Get($"{prefix}_Step", 0);

                if (savedPageIndex >= 0)
                {
                    var viewer = BookViewerPage.CreateAtPageIndex(
                        book.FolderPath,
                        savedPageIndex,
                        savedSectionId,
                        savedStep);
                    await Navigation.PushAsync(viewer);
                    return;
                }

                await OpenBookAsync(book);
            }
            catch (Exception ex)
            {
                await DisplayAlert("Error", ex.Message, "OK");
            }
        }

        private async void OnContinueReadingTapped(object sender, TappedEventArgs e)
            => await ResumeReadingAsync(_continueReadingBook);

        private async void OnContinueReadingClicked(object sender, EventArgs e)
            => await ResumeReadingAsync(_continueReadingBook);

        private async void OnBookTapped(object sender, TappedEventArgs e)
        {
            if ((sender as BindableObject)?.BindingContext is not LibraryBook book)
                return;

            if (_longPressedBook == book &&
                (DateTime.UtcNow - _longPressTime).TotalMilliseconds < 1000)
            {
                _longPressedBook = null;
                return;
            }

            if (_isSelectMode)
            {
                ToggleBookSelection(book);
                return;
            }

            await OpenBookAsync(book);
        }

        private async void OnBookLongPressed(object sender, EventArgs e)
        {
            if (_isBusy) return;

            if (sender is not BookViewer.Behaviors.LongPressBehavior behavior)
                return;

            if (behavior.CommandParameter is not LibraryBook book)
                return;

            _longPressedBook = book;
            _longPressTime = DateTime.UtcNow;

            if (!_isSelectMode)
            {
                SetSelectMode(true);
                ToggleBookSelection(book);
                return;
            }

            await ConfirmDeleteBookAsync(book);
        }

        private async Task ConfirmDeleteBookAsync(LibraryBook book)
        {
            if (book == null) return;

            var confirm = await DisplayAlert(
                "Remove Book",
                $"Delete \"{book.Title}\" (book_{book.BookId}) from your shelf?\n\nThis removes the downloaded files from disk.",
                "Delete", "Cancel");

            if (!confirm) return;

            await DeleteBooksInternalAsync(new[] { book });
        }

        private async void OnDeleteSelectedClicked(object sender, EventArgs e)
        {
            if (_isBusy || _selectedBooks.Count == 0) return;

            var targets = _selectedBooks.ToList();
            var confirm = await DisplayAlert(
                "Delete Selected Books",
                $"Delete {targets.Count} selected book(s) from your shelf?\n\nThis removes the downloaded files from disk.",
                "Delete", "Cancel");

            if (!confirm) return;

            await DeleteBooksInternalAsync(targets);
        }

        private async Task DeleteBooksInternalAsync(IReadOnlyList<LibraryBook> targets)
        {
            _isBusy = true;
            UpdateSelectionUi();

            int deletedCount = 0;
            var failures = new List<string>();

            try
            {
                foreach (var book in targets)
                    book.CoverImageSource = null;

                BooksCollection.ItemsSource = null;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(150);

                foreach (var book in targets)
                {
                    try
                    {
                        if (Directory.Exists(book.FolderPath))
                            Directory.Delete(book.FolderPath, true);

                        var prefix = GetBookPrefPrefix(book.FolderPath);
                        Preferences.Default.Remove($"{prefix}_PageIndex");
                        Preferences.Default.Remove($"{prefix}_TotalPages");
                        Preferences.Default.Remove($"{prefix}_SectionId");
                        Preferences.Default.Remove($"{prefix}_Step");

                        _allBooks.Remove(book);
                        _books.Remove(book);
                        _selectedBooks.Remove(book);
                        deletedCount++;
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"book_{book.BookId}: {ex.Message}");
                    }
                }

                if (_selectedBooks.Count == 0)
                    _isSelectMode = false;

                if (BookCountBadge != null)
                    BookCountBadge.Text = _allBooks.Count.ToString();

                UpdateContinueReadingCard();
                ApplyFilter();
                UpdateSelectionUi();

                if (failures.Count > 0)
                {
                    await DisplayAlert("Delete Partial",
                        $"Deleted {deletedCount} book(s), {failures.Count} failed:\n\n" + string.Join("\n", failures),
                        "OK");
                }
                else if (deletedCount > 0)
                {
                    StatusLabel.Text = deletedCount == 1
                        ? "Removed 1 volume"
                        : $"Removed {deletedCount} volumes";
                }
            }
            finally
            {
                _isBusy = false;
                UpdateSelectionUi();
            }
        }

        private async void OnExportSelectedClicked(object sender, EventArgs e)
        {
            if (_isBusy || _selectedBooks.Count == 0) return;

            var targets = _selectedBooks.ToList();
            bool includeAnswers = await DisplayAlert(
                "Export PDF",
                $"Export {targets.Count} selected book(s) to PDF?",
                "With Answers", "Without Answers");

            _isBusy = true;
            UpdateSelectionUi();

            var exportsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "BookViewer", "Exports");
            Directory.CreateDirectory(exportsDir);

            int exported = 0;
            var failures = new List<string>();

            try
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var book = targets[i];
                    var bookService = new BookService();
                    await bookService.LoadBookAsync(book.FolderPath);

                    if (bookService.PageFiles.Count == 0)
                    {
                        failures.Add($"book_{book.BookId}: No pages found");
                        continue;
                    }

                    var safeId = string.IsNullOrWhiteSpace(book.BookId)
                        ? Path.GetFileName(book.FolderPath)
                        : $"book_{book.BookId}";
                    var outputPath = Path.Combine(exportsDir, $"{safeId}.pdf");

                    var pdfService = new PdfExportService(bookService);
                    var tcs = new TaskCompletionSource<bool>();

                    EventHandler<int> progressHandler = (s, p) =>
                    {
                        Dispatcher.Dispatch(() =>
                            StatusLabel.Text = $"[{i + 1}/{targets.Count}] Exporting {safeId}: {p}%");
                    };

                    EventHandler<string> completeHandler = null!;
                    EventHandler<string> errorHandler = null!;

                    completeHandler = (s, path) =>
                    {
                        pdfService.OnProgress -= progressHandler;
                        pdfService.OnComplete -= completeHandler;
                        pdfService.OnError -= errorHandler;
                        tcs.TrySetResult(true);
                    };

                    errorHandler = (s, err) =>
                    {
                        pdfService.OnProgress -= progressHandler;
                        pdfService.OnComplete -= completeHandler;
                        pdfService.OnError -= errorHandler;
                        failures.Add($"{safeId}: {err}");
                        tcs.TrySetResult(false);
                    };

                    pdfService.OnProgress += progressHandler;
                    pdfService.OnComplete += completeHandler;
                    pdfService.OnError += errorHandler;

                    await pdfService.ExportBookAsPdfAsync(
                        outputPath,
                        includeAnswers: includeAnswers,
                        includeTeacherNotes: includeAnswers,
                        includeStudentAnswers: includeAnswers);

                    if (await tcs.Task)
                        exported++;
                }

                StatusLabel.Text = $"Exported {exported}/{targets.Count} PDF(s) to {exportsDir}";
                await DisplayAlert(
                    "Export PDF",
                    failures.Count == 0
                        ? $"Exported {exported} PDF(s) to:\n{exportsDir}"
                        : $"Exported {exported}/{targets.Count} PDF(s).\n\nErrors:\n" + string.Join("\n", failures),
                    "OK");
            }
            finally
            {
                _isBusy = false;
                UpdateSelectionUi();
            }
        }

        private async void OnRefreshClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;
            LoadBooks();
            await Task.CompletedTask;
        }

        private async void OnDownloadClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;

            var number = await DisplayPromptAsync(
                "Add Book",
                "Enter book number:",
                "Download", "Cancel", "", -1, Keyboard.Numeric);

            if (!int.TryParse(number, out int bookNumber))
                return;

            var downloadService = new Services.DownloadService();
            var tcs = new TaskCompletionSource<bool>();

            StatusLabel.Text = $"Downloading book_{bookNumber}: 0%";

            downloadService.OnProgress += (s, progress) =>
            {
                Dispatcher.Dispatch(() => StatusLabel.Text = $"Downloading book_{bookNumber}: {progress}%");
            };

            downloadService.OnComplete += (s, bookPath) =>
            {
                Dispatcher.Dispatch(() =>
                {
                    LoadBooks();
                    StatusLabel.Text = $"Added book_{bookNumber}";
                });
                tcs.TrySetResult(true);
            };

            downloadService.OnError += (s, error) =>
            {
                Dispatcher.Dispatch(() =>
                {
                    StatusLabel.Text = error;
                });
                tcs.TrySetResult(false);
            };

            await downloadService.DownloadBookAsync(bookNumber);
            await tcs.Task;
        }

        private async void OnBatchDownloadClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;

            var startInput = await DisplayPromptAsync(
                "Batch Download",
                "Start book number:",
                "Next",
                "Cancel",
                "",
                -1,
                Keyboard.Numeric);

            if (string.IsNullOrWhiteSpace(startInput))
                return;

            if (!int.TryParse(startInput.Trim(), out int startNum) || startNum <= 0)
            {
                await DisplayAlert("Batch Download", "Invalid start number.", "OK");
                return;
            }

            var endInput = await DisplayPromptAsync(
                "Batch Download",
                $"End book number (start: {startNum}):",
                "Download",
                "Cancel",
                "",
                -1,
                Keyboard.Numeric);

            if (string.IsNullOrWhiteSpace(endInput))
                return;

            if (!int.TryParse(endInput.Trim(), out int endNum) || endNum <= 0)
            {
                await DisplayAlert("Batch Download", "Invalid end number.", "OK");
                return;
            }

            if (endNum < startNum)
            {
                await DisplayAlert("Batch Download",
                    "End number must be greater than or equal to start number.", "OK");
                return;
            }

            const int MAX_RANGE = 200;
            if (endNum - startNum + 1 > MAX_RANGE)
            {
                await DisplayAlert("Batch Download",
                    $"Range too large (max {MAX_RANGE} books at a time).", "OK");
                return;
            }

            var bookNumbers = new List<int>();
            for (int n = startNum; n <= endNum; n++)
                bookNumbers.Add(n);

            var proceed = await DisplayAlert(
                "Batch Download",
                $"Download {bookNumbers.Count} book(s):\n\n{startNum} → {endNum}",
                "Download", "Cancel");

            if (!proceed) return;

            var booksDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "BookViewer", "Books");

            int success = 0;
            int skipped = 0;
            int failed = 0;
            var failures = new List<string>();

            var downloadService = new Services.DownloadService();

            for (int i = 0; i < bookNumbers.Count; i++)
            {
                var bookNumber = bookNumbers[i];
                var finalDir = Path.Combine(booksDir, $"book_{bookNumber}");

                if (Directory.Exists(finalDir))
                {
                    skipped++;
                    Dispatcher.Dispatch(() =>
                        StatusLabel.Text = $"[{i + 1}/{bookNumbers.Count}] book_{bookNumber} already exists, skipping");
                    continue;
                }

                var current = i + 1;
                var total = bookNumbers.Count;
                Dispatcher.Dispatch(() =>
                    StatusLabel.Text = $"[{current}/{total}] Downloading book_{bookNumber}...");

                var tcs = new TaskCompletionSource<bool>();

                EventHandler<int> progressHandler = (s, p) =>
                {
                    Dispatcher.Dispatch(() =>
                        StatusLabel.Text = $"[{current}/{total}] book_{bookNumber}: {p}%");
                };

                EventHandler<string> completeHandler = null;
                EventHandler<string> errorHandler = null;

                completeHandler = (s, path) =>
                {
                    downloadService.OnProgress -= progressHandler;
                    downloadService.OnComplete -= completeHandler;
                    downloadService.OnError -= errorHandler;
                    tcs.TrySetResult(true);
                };

                errorHandler = (s, error) =>
                {
                    downloadService.OnProgress -= progressHandler;
                    downloadService.OnComplete -= completeHandler;
                    downloadService.OnError -= errorHandler;
                    tcs.TrySetResult(false);
                };

                downloadService.OnProgress += progressHandler;
                downloadService.OnComplete += completeHandler;
                downloadService.OnError += errorHandler;

                try
                {
                    await downloadService.DownloadBookAsync(bookNumber);
                    var ok = await tcs.Task;

                    if (ok)
                        success++;
                    else
                    {
                        failed++;
                        failures.Add(bookNumber.ToString());
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    failures.Add($"{bookNumber}: {ex.Message}");
                }
            }

            LoadBooks();

            var summary = $"Batch download complete.\n\n" +
                          $"Success: {success}\n" +
                          $"Skipped (already exists): {skipped}\n" +
                          $"Failed: {failed}";

            if (failures.Count > 0)
                summary += "\n\nFailed books:\n" + string.Join("\n", failures);

            StatusLabel.Text = $"{success} downloaded, {skipped} skipped, {failed} failed";
            await DisplayAlert("Batch Download", summary, "OK");
        }
    }
}
