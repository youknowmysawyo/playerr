using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;

namespace playerr
{
    public partial class MainWindow
    {
        private void ShowArtistAlbumsDiagnostic(
            IList<LibraryItem> sourceItems,
            IList<LibraryItem> finalItems)
        {
            var report = new StringBuilder();

            report.AppendLine("Диагностика поиска «слава кпсс»");
            report.AppendLine();

            report.AppendLine(
                $"Исходная выдача: {sourceItems.Count} строк.");

            int distinctSourceAlbumIds = sourceItems
                .Where(item => !string.IsNullOrWhiteSpace(item.AlbumId))
                .Select(item => item.AlbumId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            report.AppendLine(
                $"Различных AlbumId: {distinctSourceAlbumIds}.");

            AppendDuplicateGroups(
                report,
                "Повторяющиеся AlbumId в исходной выдаче:",
                sourceItems,
                item => item.AlbumId);

            AppendDuplicateGroups(
                report,
                "Повторяющиеся названия в исходной выдаче:",
                sourceItems,
                item => NormalizeSearchText(item.Title));

            report.AppendLine();
            report.AppendLine(
                $"Итоговый список: {finalItems.Count} строк.");

            report.AppendLine(
                $"Активных: {finalItems.Count(item => item.IsActive)}; " +
                $"продолжение: {finalItems.Count(item => !item.IsActive)}.");

            AppendDuplicateGroups(
                report,
                "Повторяющиеся AlbumId в итоговом списке:",
                finalItems,
                item => item.AlbumId);

            AppendDuplicateGroups(
                report,
                "Повторяющиеся названия в итоговом списке:",
                finalItems,
                item => NormalizeSearchText(item.Title));

            report.AppendLine();
            report.AppendLine("Строки исходной выдачи:");

            AppendRows(report, sourceItems);

            report.AppendLine();
            report.AppendLine("Строки итогового списка:");

            AppendRows(report, finalItems);

            MessageBox.Show(
                this,
                report.ToString(),
                "Диагностика повторяющихся альбомов",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }


        private static void AppendDuplicateGroups(
            StringBuilder report,
            string heading,
            IEnumerable<LibraryItem> items,
            Func<LibraryItem, string?> keySelector)
        {
            var groups = items
                .Select(item => new
                {
                    Item = item,
                    Key = keySelector(item)
                })
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                .GroupBy(
                    entry => entry.Key!,
                    StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            report.AppendLine(heading);

            if (groups.Count == 0)
            {
                report.AppendLine("  нет");
                return;
            }

            foreach (var group in groups)
            {
                report.AppendLine(
                    $"  «{group.First().Item.Title}» — {group.Count()} шт.");

                foreach (var entry in group)
                {
                    report.AppendLine(
                        $"    AlbumId: {entry.Item.AlbumId ?? "(пусто)"}");
                }
            }
        }


        private static void AppendRows(
            StringBuilder report,
            IList<LibraryItem> items)
        {
            const int maximumRows = 80;

            for (int i = 0; i < items.Count && i < maximumRows; i++)
            {
                LibraryItem item = items[i];

                report.AppendLine(
                    $"{i + 1}. {(item.IsActive ? "АКТИВНЫЙ" : "продолжение")}; " +
                    $"Opacity={item.ItemOpacity:0.00}; " +
                    $"AlbumId={item.AlbumId ?? "(пусто)"}; " +
                    $"ArtistId={item.ArtistId ?? "(пусто)"}; " +
                    $"«{item.Title}»");
            }

            if (items.Count > maximumRows)
            {
                report.AppendLine(
                    $"… ещё {items.Count - maximumRows} строк не показано.");
            }
        }
    }
}
