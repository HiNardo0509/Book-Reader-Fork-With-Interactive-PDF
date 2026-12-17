using BookViewer.Services;
using Microsoft.Maui.Controls;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace BookViewer.Views
{
    public partial class BookIndexPage : ContentPage
    {
        public class IndexRow
        {
            public string Id { get; set; } = "";
            public string IdLabel => $"#{Id}";
            public string Name { get; set; } = "";
            public bool IsInstalled { get; set; }
            public string StatusText => IsInstalled ? "Installed on device" : "Not downloaded";
            public string ActionText => IsInstalled ? "Installed" : "Download";
        }

        private readonly BookIndexService _indexService = new();
        private readonly List<IndexRow> _allRows = new();
        private bool _isBusy;

        public BookIndexPage()
        {
            InitializeComponent();
            NavigationPage.SetHasNavigationBar(this, false);
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            await ReloadIndexAsync();
        }

        private async Task ReloadIndexAsync()
        {
            var booksDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "BookViewer", "Books");

            var entries = await _indexService.LoadIndexAsync();

            _allRows.Clear();
            foreach (var e in entries)
            {
                bool installed = Directory.Exists(Path.Combine(booksDir, $"book_{e.Id}"));
                _allRows.Add(new IndexRow
                {
                    Id = e.Id,
                    Name = e.Name,
                    IsInstalled = installed
                });
            }

            CountBadge.Text = _allRows.Count.ToString();
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            var query = SearchEntry?.Text?.Trim() ?? "";

            var filtered = string.IsNullOrEmpty(query)
                ? _allRows
                : _allRows.Where(r =>
                        r.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        r.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            IndexCollection.ItemsSource = null;
            IndexCollection.ItemsSource = filtered;

            if (!_isBusy)
            {
                StatusLabel.Text = string.IsNullOrEmpty(query)
                    ? $"{_allRows.Count} indexed book(s)"
                    : $"Showing {filtered.Count} of {_allRows.Count} indexed book(s)";
            }
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

        private void OnClearSearchClicked(object sender, EventArgs e)
        {
            if (SearchEntry != null)
            {
                SearchEntry.Text = "";
                ApplyFilter();
            }
        }

        private async void OnRefreshClicked(object sender, EventArgs e)
        {
            if (_isBusy) return;
            await ReloadIndexAsync();
        }

        private async void OnBackClicked(object sender, EventArgs e) => await Navigation.PopAsync();

        private async void OnIndexRangeClicked(object sender, EventArgs e)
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
            IndexRangeButton.IsEnabled = false;

            EventHandler<string> statusHandler = (s, msg) =>
                Dispatcher.Dispatch(() => StatusLabel.Text = msg);

            _indexService.OnStatus += statusHandler;

            try
            {
                var added = await _indexService.IndexRangeAsync(startNum, endNum, skipExisting: true);
                await ReloadIndexAsync();
                await DisplayAlert(
                    "Indexer Complete",
                    $"Indexed {added.Count} new book(s).\n\nSaved to:\n{_indexService.IndexFilePath}",
                    "OK");
            }
            finally
            {
                _indexService.OnStatus -= statusHandler;
                _isBusy = false;
                IndexRangeButton.IsEnabled = true;
                ApplyFilter();
            }
        }

        private async void OnEntryTapped(object sender, TappedEventArgs e)
        {
            if (_isBusy) return;
            if ((sender as BindableObject)?.BindingContext is not IndexRow row)
                return;

            if (row.IsInstalled)
            {
                await DisplayAlert("Already Installed", $"#{row.Id} — {row.Name} is already on your bookshelf.", "OK");
                return;
            }

            if (!int.TryParse(row.Id, out int bookNumber))
                return;

            var confirm = await DisplayAlert(
                "Download Book",
                $"Download \"{row.Name}\" (#{row.Id})?",
                "Download", "Cancel");
            if (!confirm) return;

            _isBusy = true;
            IndexRangeButton.IsEnabled = false;

            var downloadService = new DownloadService();
            var tcs = new TaskCompletionSource<bool>();

            StatusLabel.Text = $"Downloading book_{bookNumber}: 0%";

            downloadService.OnProgress += (s, progress) =>
                Dispatcher.Dispatch(() => StatusLabel.Text = $"Downloading book_{bookNumber}: {progress}%");

            downloadService.OnComplete += (s, path) =>
            {
                Dispatcher.Dispatch(() => StatusLabel.Text = $"Added book_{bookNumber}");
                tcs.TrySetResult(true);
            };

            downloadService.OnError += (s, err) =>
            {
                Dispatcher.Dispatch(() => StatusLabel.Text = err);
                tcs.TrySetResult(false);
            };

            try
            {
                await downloadService.DownloadBookAsync(bookNumber);
                await tcs.Task;
                await ReloadIndexAsync();
            }
            finally
            {
                _isBusy = false;
                IndexRangeButton.IsEnabled = true;
                ApplyFilter();
            }
        }
    }
}
