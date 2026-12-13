using System.IO;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;

namespace WitchDrawer.App.ViewModels;

internal static class DrawerItemSorter
{
    private sealed record DrawerSortEntry(
        DrawerItemViewModel Item,
        string Name,
        string ItemType,
        long Size,
        DateTime ModifiedDateUtc);

    internal static IReadOnlyList<DrawerItemViewModel> SortDrawerItems(
        IReadOnlyList<DrawerItemViewModel> items,
        DrawerItemSortMode sortMode,
        Func<DrawerItemViewModel, DrawerItemSortMode, (long Size, DateTime ModifiedDateUtc)>? readMetadata = null)
    {
        if (sortMode == DrawerItemSortMode.Free)
        {
            return items;
        }

        var entries = items.Select(item => CreateDrawerSortEntry(item, sortMode, readMetadata)).ToArray();
        IOrderedEnumerable<DrawerSortEntry> ordered = sortMode switch
        {
            DrawerItemSortMode.Size => entries
                .OrderBy(entry => entry.Size)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase),
            DrawerItemSortMode.ItemType => entries
                .OrderBy(entry => entry.ItemType, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase),
            DrawerItemSortMode.ModifiedDate => entries
                .OrderByDescending(entry => entry.ModifiedDateUtc)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => entries.OrderBy(
                entry => entry.Name,
                StringComparer.CurrentCultureIgnoreCase)
        };

        return ordered.Select(entry => entry.Item).ToArray();
    }

    private static DrawerSortEntry CreateDrawerSortEntry(
        DrawerItemViewModel item,
        DrawerItemSortMode sortMode,
        Func<DrawerItemViewModel, DrawerItemSortMode, (long Size, DateTime ModifiedDateUtc)>? readMetadata)
    {
        var path = item.PathLabel;
        try
        {
            var itemType = item.Model.ItemKind == ItemKind.Directory
                ? Strings.Get("Folder")
                : Path.GetExtension(path);
            if (string.IsNullOrWhiteSpace(itemType))
            {
                itemType = Strings.Get("File");
            }

            // 名称与类型只依赖模型及路径文本；慢盘/网络路径无需查询文件系统。
            var metadata = sortMode is DrawerItemSortMode.Size or DrawerItemSortMode.ModifiedDate
                ? (readMetadata ?? ReadDrawerSortMetadata)(item, sortMode)
                : (Size: long.MaxValue, ModifiedDateUtc: DateTime.MinValue);

            return new DrawerSortEntry(
                item,
                item.DisplayName,
                itemType,
                metadata.Size,
                metadata.ModifiedDateUtc);
        }
        catch
        {
            return new DrawerSortEntry(
                item,
                item.DisplayName,
                item.KindLabel,
                long.MaxValue,
                DateTime.MinValue);
        }
    }

    private static (long Size, DateTime ModifiedDateUtc) ReadDrawerSortMetadata(
        DrawerItemViewModel item,
        DrawerItemSortMode sortMode)
    {
        if (item.Model.ItemKind == ItemKind.Directory)
        {
            return (-1, sortMode == DrawerItemSortMode.ModifiedDate
                ? Directory.GetLastWriteTimeUtc(item.PathLabel)
                : DateTime.MinValue);
        }

        var fileInfo = new FileInfo(item.PathLabel);
        if (!fileInfo.Exists)
        {
            return (long.MaxValue, DateTime.MinValue);
        }

        return sortMode == DrawerItemSortMode.Size
            ? (fileInfo.Length, DateTime.MinValue)
            : (long.MaxValue, fileInfo.LastWriteTimeUtc);
    }
}
