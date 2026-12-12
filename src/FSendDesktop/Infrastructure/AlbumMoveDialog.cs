using FSendDesktop.Models;
using FSendDesktop.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace FSendDesktop.Infrastructure;

/// <summary>相册移动/复制选择弹窗结果。</summary>
public sealed record AlbumMoveResult(
    bool Confirmed,
    bool IsMove,
    string? TargetAlbumPath,
    IReadOnlyList<FileEntry> SucceededEntries);

/// <summary>「移动 / 复制到相册」选择弹窗（支持模式切换、相册搜索过滤、批量移动/复制与同名冲突处理）。</summary>
public static class AlbumMoveDialog
{
    public static async Task<AlbumMoveResult> ShowAsync(
        IReadOnlyList<FileEntry> entries,
        DeviceSession session,
        XamlRoot xamlRoot,
        string? currentAlbumPath = null,
        Action? onChanged = null,
        Action<IReadOnlyList<FileEntry>, string>? onMoved = null)
    {
        if (entries is null || entries.Count == 0 || session is null || xamlRoot is null)
            return new AlbumMoveResult(false, true, null, Array.Empty<FileEntry>());

        var targets = entries
            .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.AbsolutePath))
            .DistinctBy(e => e.AbsolutePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targets.Count == 0)
            return new AlbumMoveResult(false, true, null, Array.Empty<FileEntry>());

        bool isMove = true;
        AlbumEntry? selectedAlbum = null;
        List<AlbumEntry> allAlbums = new();

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = targets.Count == 1
                ? $"移动 / 复制「{targets[0].Name}」"
                : $"移动 / 复制 {targets.Count} 项",
            PrimaryButtonText = "移动到此相册",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        var root = new Grid
        {
            MinWidth = 440,
            MaxWidth = 520,
            RowSpacing = 12
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(280) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: 操作模式切换（移动 / 复制）
        var modeRow = new Grid { ColumnSpacing = 12 };
        modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var modeSwitchBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3),
            Background = TryGetBrush("AppSurfaceBrush"),
            BorderBrush = TryGetBrush("AppStrokeBrush"),
            BorderThickness = new Thickness(1)
        };
        var modeSwitchPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4
        };
        var moveToggle = new ToggleButton
        {
            Content = "移动",
            IsChecked = true,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 5, 14, 5),
            BorderThickness = new Thickness(0)
        };
        var copyToggle = new ToggleButton
        {
            Content = "复制",
            IsChecked = false,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 5, 14, 5),
            BorderThickness = new Thickness(0)
        };
        modeSwitchPanel.Children.Add(moveToggle);
        modeSwitchPanel.Children.Add(copyToggle);
        modeSwitchBorder.Child = modeSwitchPanel;

        var modeHint = new TextBlock
        {
            Text = "将所选文件从原位置移至目标相册",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = TryGetBrush("AppInkTertiaryBrush")
        };
        Grid.SetColumn(modeHint, 1);
        modeRow.Children.Add(modeSwitchBorder);
        modeRow.Children.Add(modeHint);
        Grid.SetRow(modeRow, 0);
        root.Children.Add(modeRow);

        // Row 1: 搜索过滤框
        var searchBox = new AutoSuggestBox
        {
            PlaceholderText = "搜索相册名称或路径",
            QueryIcon = new SymbolIcon(Symbol.Find),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetRow(searchBox, 1);
        root.Children.Add(searchBox);

        // Row 2: 相册列表容器
        var listBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = TryGetBrush("AppLayerBrush"),
            BorderBrush = TryGetBrush("AppStrokeBrush"),
            BorderThickness = new Thickness(1)
        };
        var listContainer = new Grid();
        var albumListView = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            Padding = new Thickness(4)
        };

        var loadingPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        loadingPanel.Children.Add(new ProgressRing { IsActive = true, Width = 22, Height = 22 });
        loadingPanel.Children.Add(new TextBlock
        {
            Text = "正在加载相册…",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TryGetBrush("AppInkSecondaryBrush")
        });

        var emptyPanel = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var emptyText = new TextBlock
        {
            Text = "暂无可选相册",
            FontSize = 13,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340,
            Foreground = TryGetBrush("AppInkTertiaryBrush")
        };
        var retryButton = new Button
        {
            Content = "重试",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        emptyPanel.Children.Add(emptyText);
        emptyPanel.Children.Add(retryButton);

        listContainer.Children.Add(albumListView);
        listContainer.Children.Add(loadingPanel);
        listContainer.Children.Add(emptyPanel);
        listBorder.Child = listContainer;
        Grid.SetRow(listBorder, 2);
        root.Children.Add(listBorder);

        // Row 3: 提示信息（例如全部已在目标相册时）
        var inlineHint = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TryGetBrush("AppAccentBrush"),
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(inlineHint, 3);
        root.Children.Add(inlineHint);

        dialog.Content = root;

        void UpdateActionState()
        {
            dialog.PrimaryButtonText = isMove ? "移动到此相册" : "复制到此相册";
            modeHint.Text = isMove ? "将所选文件从原位置移至目标相册" : "保留原文件并复制到目标相册";
            dialog.IsPrimaryButtonEnabled = selectedAlbum is not null;

            if (isMove && selectedAlbum is not null)
            {
                int alreadyCount = targets.Count(t => PathsEqual(GetParentDir(t.AbsolutePath), selectedAlbum.Path));
                if (alreadyCount == targets.Count)
                {
                    inlineHint.Text = $"所选文件已在「{selectedAlbum.DisplayName}」中，确认后将跳过移动（可切换为「复制」）。";
                    inlineHint.Visibility = Visibility.Visible;
                }
                else if (alreadyCount > 0)
                {
                    inlineHint.Text = $"其中 {alreadyCount} 项已在「{selectedAlbum.DisplayName}」中，将自动跳过并移动其余 {targets.Count - alreadyCount} 项。";
                    inlineHint.Visibility = Visibility.Visible;
                }
                else
                {
                    inlineHint.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                inlineHint.Visibility = Visibility.Collapsed;
            }
        }

        void ApplyFilter()
        {
            var kw = searchBox.Text.Trim();
            var filtered = string.IsNullOrEmpty(kw)
                ? allAlbums
                : allAlbums.Where(a =>
                    a.DisplayName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    a.Path.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();

            var prevPath = selectedAlbum?.Path;
            albumListView.Items.Clear();
            ListViewItem? itemToSelect = null;

            foreach (var album in filtered)
            {
                bool isCurrent = PathsEqual(album.Path, currentAlbumPath);
                var row = BuildAlbumRow(album, isCurrent);
                var item = new ListViewItem
                {
                    Content = row,
                    Tag = album,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 6, 8, 6)
                };
                albumListView.Items.Add(item);
                if (prevPath is not null && PathsEqual(album.Path, prevPath))
                    itemToSelect = item;
            }

            if (itemToSelect is not null)
                albumListView.SelectedItem = itemToSelect;
            else
                selectedAlbum = null;

            emptyText.Text = allAlbums.Count == 0 ? "暂无可选相册文件夹" : "没有匹配的相册";
            retryButton.Visibility = Visibility.Collapsed;
            emptyPanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateActionState();
        }

        moveToggle.Click += (_, _) =>
        {
            isMove = true;
            moveToggle.IsChecked = true;
            copyToggle.IsChecked = false;
            UpdateActionState();
        };
        copyToggle.Click += (_, _) =>
        {
            isMove = false;
            moveToggle.IsChecked = false;
            copyToggle.IsChecked = true;
            UpdateActionState();
        };
        searchBox.TextChanged += (_, _) => ApplyFilter();
        albumListView.SelectionChanged += (_, _) =>
        {
            selectedAlbum = (albumListView.SelectedItem as ListViewItem)?.Tag as AlbumEntry;
            UpdateActionState();
        };

        using var loadCts = new CancellationTokenSource();
        dialog.Closed += (_, _) => loadCts.Cancel();

        async Task LoadAlbumsAsync()
        {
            loadingPanel.Visibility = Visibility.Visible;
            emptyPanel.Visibility = Visibility.Collapsed;
            retryButton.Visibility = Visibility.Collapsed;
            albumListView.Items.Clear();

            try
            {
                allAlbums = await LoadAllAlbumsFlatAsync(session.Client, loadCts.Token);
                loadingPanel.Visibility = Visibility.Collapsed;
                ApplyFilter();
            }
            catch (OperationCanceledException)
            {
                // 弹窗已关闭
            }
            catch (Exception ex)
            {
                loadingPanel.Visibility = Visibility.Collapsed;
                emptyText.Text = $"加载相册失败：{ex.Message}";
                retryButton.Visibility = Visibility.Visible;
                emptyPanel.Visibility = Visibility.Visible;
                Log.Write("AlbumMoveDialog", $"ListAlbumsAsync failed: {ex.Message}");
            }
        }

        retryButton.Click += async (_, _) => await LoadAlbumsAsync();
        dialog.Loaded += async (_, _) => await LoadAlbumsAsync();

        var dialogResult = await dialog.ShowAsync();
        if (dialogResult != ContentDialogResult.Primary || selectedAlbum is null)
            return new AlbumMoveResult(false, isMove, null, Array.Empty<FileEntry>());

        return await ExecuteCopyMoveAsync(
            targets,
            selectedAlbum,
            isMove,
            session,
            xamlRoot,
            currentAlbumPath,
            onChanged,
            onMoved);
    }

    private static async Task<AlbumMoveResult> ExecuteCopyMoveAsync(
        List<FileEntry> targets,
        AlbumEntry targetAlbum,
        bool isMove,
        DeviceSession session,
        XamlRoot xamlRoot,
        string? currentAlbumPath,
        Action? onChanged,
        Action<IReadOnlyList<FileEntry>, string>? onMoved)
    {
        var destPath = targetAlbum.Path;
        var verb = isMove ? "移动" : "复制";

        var toProcess = new List<FileEntry>();
        var skippedSameDir = new List<FileEntry>();
        foreach (var item in targets)
        {
            if (isMove && PathsEqual(GetParentDir(item.AbsolutePath), destPath))
                skippedSameDir.Add(item);
            else
                toProcess.Add(item);
        }

        if (toProcess.Count == 0)
        {
            await ShowInfoAsync(xamlRoot, "无需移动", $"所选文件已在「{targetAlbum.DisplayName}」中，无需移动。");
            return new AlbumMoveResult(true, isMove, destPath, Array.Empty<FileEntry>());
        }

        var succeeded = new List<FileEntry>();
        var errors = new List<string>();
        int skippedConflict = 0;

        using var opCts = new CancellationTokenSource();
        var progressBar = new ProgressBar
        {
            Maximum = toProcess.Count,
            Value = 0,
            IsIndeterminate = toProcess.Count == 1
        };
        var progressText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = $"正在{verb}到「{targetAlbum.DisplayName}」…"
        };
        var progressPanel = new StackPanel { Spacing = 10 };
        progressPanel.Children.Add(progressBar);
        progressPanel.Children.Add(progressText);

        var progressDialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = $"正在{verb}",
            Content = progressPanel,
            CloseButtonText = "取消"
        };

        bool suppressCancelOnClose = false;
        bool progressOpen = false;
        progressDialog.Closed += (_, _) =>
        {
            if (!suppressCancelOnClose) opCts.Cancel();
        };

        void ShowProgress()
        {
            if (progressOpen) return;
            suppressCancelOnClose = false;
            progressOpen = true;
            _ = progressDialog.ShowAsync();
        }

        async Task HideProgressAsync()
        {
            if (!progressOpen) return;
            suppressCancelOnClose = true;
            progressOpen = false;
            try { progressDialog.Hide(); } catch { }
            await Task.Delay(50);
        }

        try
        {
            ShowProgress();

            for (int i = 0; i < toProcess.Count; i++)
            {
                opCts.Token.ThrowIfCancellationRequested();
                var item = toProcess[i];
                progressText.Text = toProcess.Count == 1
                    ? $"正在{verb}「{item.Name}」→「{targetAlbum.DisplayName}」…"
                    : $"({i + 1}/{toProcess.Count}) 正在{verb}「{item.Name}」…";

                int action = 0;
                while (true)
                {
                    try
                    {
                        await session.Client.CopyMoveAsync(item.AbsolutePath, destPath, action, isMove, opCts.Token);
                        if (isMove)
                            ThumbLoader.Instance.Invalidate(item.AbsolutePath);
                        succeeded.Add(item);
                        break;
                    }
                    catch (InvalidOperationException ex) when (IsConflictError(ex))
                    {
                        await HideProgressAsync();
                        var conflictDialog = new ContentDialog
                        {
                            XamlRoot = xamlRoot,
                            Title = $"{item.Name} 已存在",
                            Content = $"目标相册「{targetAlbum.DisplayName}」中已存在同名文件，请选择处理方式：",
                            PrimaryButtonText = "替换",
                            SecondaryButtonText = "保留两者",
                            CloseButtonText = "跳过",
                            DefaultButton = ContentDialogButton.Secondary
                        };
                        var choice = await conflictDialog.ShowAsync();
                        if (choice == ContentDialogResult.None)
                        {
                            skippedConflict++;
                            break;
                        }
                        action = choice == ContentDialogResult.Primary ? 1 : 2;
                        if (i < toProcess.Count) ShowProgress();
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.Error("AlbumMoveDialog", $"{verb} failed [{item.AbsolutePath} -> {destPath}]", ex);
                        errors.Add($"{item.Name}：{TransferHelper.FormatError(ex)}");
                        break;
                    }
                }

                progressBar.Value = i + 1;
            }
        }
        catch (OperationCanceledException)
        {
            // 用户取消后续项
        }
        finally
        {
            await HideProgressAsync();
        }

        if (succeeded.Count > 0)
        {
            if (isMove)
            {
                if (onMoved is not null)
                    onMoved.Invoke(succeeded, destPath);
                else
                    onChanged?.Invoke();
            }
            else if (onMoved is null || (currentAlbumPath is not null && PathsEqual(destPath, currentAlbumPath)))
            {
                onChanged?.Invoke();
            }
        }

        // 反馈弹窗
        if (opCts.IsCancellationRequested && succeeded.Count == 0 && errors.Count == 0)
            return new AlbumMoveResult(true, isMove, destPath, succeeded);

        if (errors.Count == 0 && skippedSameDir.Count == 0 && skippedConflict == 0 && !opCts.IsCancellationRequested)
        {
            var msg = succeeded.Count == 1
                ? $"已将「{succeeded[0].Name}」{verb}到「{targetAlbum.DisplayName}」。"
                : $"已将 {succeeded.Count} 项{verb}到「{targetAlbum.DisplayName}」。";
            await ShowInfoAsync(xamlRoot, $"{verb}完成", msg);
        }
        else
        {
            var lines = new List<string>();
            if (succeeded.Count > 0) lines.Add($"成功{verb} {succeeded.Count} 项到「{targetAlbum.DisplayName}」");
            if (skippedSameDir.Count > 0) lines.Add($"已在目标相册跳过 {skippedSameDir.Count} 项");
            if (skippedConflict > 0) lines.Add($"同名跳过 {skippedConflict} 项");
            if (opCts.IsCancellationRequested) lines.Add("其余项已取消");
            if (errors.Count > 0)
            {
                lines.Add($"失败 {errors.Count} 项：");
                lines.AddRange(errors.Take(3));
                if (errors.Count > 3) lines.Add($"…另有 {errors.Count - 3} 项失败");
            }
            var title = errors.Count > 0
                ? (succeeded.Count > 0 ? $"{verb}部分完成" : $"{verb}失败")
                : $"{verb}完成";
            await ShowInfoAsync(xamlRoot, title, string.Join("\n", lines));
        }

        return new AlbumMoveResult(true, isMove, destPath, succeeded);
    }

    private static Grid BuildAlbumRow(AlbumEntry album, bool isCurrent)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = TryGetBrush("AppAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE93C",
                FontSize = 15,
                Foreground = TryGetBrush("AppAccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        row.Children.Add(iconBox);

        var infoStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };
        titleRow.Children.Add(new TextBlock
        {
            Text = album.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = TryGetBrush("AppInkBrush")
        });
        if (isCurrent)
        {
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Background = TryGetBrush("AppAccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "当前相册",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TryGetBrush("AppAccentBrush")
                }
            });
        }
        infoStack.Children.Add(titleRow);
        infoStack.Children.Add(new TextBlock
        {
            Text = album.Path,
            FontSize = 11,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = TryGetBrush("AppInkTertiaryBrush")
        });
        Grid.SetColumn(infoStack, 1);
        row.Children.Add(infoStack);

        var countText = new TextBlock
        {
            Text = $"{album.Count} 项",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TryGetBrush("AppInkSecondaryBrush")
        };
        Grid.SetColumn(countText, 2);
        row.Children.Add(countText);

        return row;
    }

    internal static async Task<List<AlbumEntry>> LoadAllAlbumsFlatAsync(FSendClient client, CancellationToken ct)
    {
        var result = new List<AlbumEntry>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedFolderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task CollectAsync(IEnumerable<AlbumEntry>? entries)
        {
            if (entries is null) return;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsFolder)
                {
                    if (entry.Children is { Count: > 0 })
                    {
                        await CollectAsync(entry.Children);
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.AlbumId) && visitedFolderIds.Add(entry.AlbumId))
                    {
                        var sub = await client.ListAlbumsAsync(entry.AlbumId, ct);
                        await CollectAsync(sub?.Children);
                    }
                }
                else if (!entry.IsSmartAlbum && !string.IsNullOrWhiteSpace(entry.Path))
                {
                    var norm = NormalizePath(entry.Path);
                    if (norm.Length > 0 && seenPaths.Add(norm))
                        result.Add(entry);
                }
            }
        }

        var top = await client.ListAlbumsAsync(null, ct);
        await CollectAsync(top?.Children);
        return result;
    }

    internal static string NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? ""
            : path.Trim().Replace('\\', '/').TrimEnd('/');

    internal static string GetParentDir(string? filePath)
    {
        var norm = NormalizePath(filePath);
        var idx = norm.LastIndexOf('/');
        if (idx == 0) return "/";
        return idx > 0 ? norm[..idx] : "";
    }

    internal static bool PathsEqual(string? a, string? b)
    {
        var na = NormalizePath(a);
        var nb = NormalizePath(b);
        return na.Length > 0 && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsConflictError(InvalidOperationException ex)
        => ex.Message.Contains("code -18", StringComparison.OrdinalIgnoreCase)
           || ex.Message.Contains("-18", StringComparison.Ordinal);

    private static Brush? TryGetBrush(string key)
    {
        if (Application.Current?.Resources is { } res && res.TryGetValue(key, out var val) && val is Brush b)
            return b;
        return null;
    }

    private static async Task ShowInfoAsync(XamlRoot xamlRoot, string title, string message)
    {
        await new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = "好"
        }.ShowAsync();
    }
}
