using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace MinimalFirewall
{
    public static class DataGridViewHelper
    {
        private const int MinRestoredWidth = 20;
        private const int MaxRestoredWidth = 2000;

        private static readonly ConditionalWeakTable<DataGridView, GridState>
            GridStates = new();

        private sealed class GridState
        {
            public HashSet<string> DesignedFillColumns { get; } = [];
            public ContextMenuStrip? ColumnMenu { get; set; }
            public bool Restoring { get; set; }
            public bool DesignCaptured { get; set; }
        }

        public static void RestoreColumnSettings(
            DataGridView grid,
            Dictionary<string, ColumnState> settings,
            AppSettings appSettings)
        {
            ArgumentNullException.ThrowIfNull(grid);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(appSettings);

            GridState gridState = GridStates.GetOrCreateValue(grid);

            // Captured once: a later scan would record the runtime fill column as designed.
            if (!gridState.DesignCaptured)
            {
                gridState.DesignCaptured = true;
                foreach (DataGridViewColumn column in grid.Columns)
                {
                    if (column.AutoSizeMode ==
                        DataGridViewAutoSizeColumnMode.Fill)
                    {
                        gridState.DesignedFillColumns.Add(column.Name);
                    }
                }
            }

            gridState.Restoring = true;

            try
            {
                grid.AutoSizeColumnsMode =
                    DataGridViewAutoSizeColumnsMode.None;
                grid.AllowUserToOrderColumns = true;
                grid.AllowUserToResizeColumns = true;

                foreach (DataGridViewColumn column in grid.Columns)
                {
                    column.AutoSizeMode =
                        DataGridViewAutoSizeColumnMode.None;
                }

                foreach (var pair in settings
                    .Where(pair => grid.Columns.Contains(pair.Key))
                    .OrderBy(pair => pair.Value.DisplayIndex))
                {
                    DataGridViewColumn column = grid.Columns[pair.Key]!;
                    ColumnState state = pair.Value;

                    if (state.DisplayIndex >= 0 &&
                        state.DisplayIndex < grid.Columns.Count)
                    {
                        column.DisplayIndex = state.DisplayIndex;
                    }

                    if (state.Width >= MinRestoredWidth)
                    {
                        column.Width = Math.Min(
                            state.Width,
                            MaxRestoredWidth);
                    }

                    if (column is not DataGridViewButtonColumn)
                    {
                        column.Visible =
                            state.Visible &&
                            (column is not DataGridViewImageColumn ||
                             appSettings.ShowAppIcons);
                    }
                }

                EnsureReadableColumn(grid, settings);
                UpdateFillColumn(grid, settings, gridState);
                ConfigureColumnMenu(
                    grid,
                    settings,
                    appSettings,
                    gridState);
            }
            finally
            {
                gridState.Restoring = false;
            }
        }

        public static void SaveColumnSettings(
            DataGridView grid,
            Dictionary<string, ColumnState> settings,
            AppSettings appSettings)
        {
            ArgumentNullException.ThrowIfNull(grid);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(appSettings);

            if (grid.IsDisposed ||
                grid.ClientSize.Width <= 0 ||
                (GridStates.TryGetValue(grid, out GridState? gridState) &&
                 gridState.Restoring))
            {
                return;
            }

            bool changed = false;

            foreach (DataGridViewColumn column in grid.Columns)
            {
                if (!settings.TryGetValue(
                        column.Name,
                        out ColumnState? state))
                {
                    state = new ColumnState
                    {
                        DisplayIndex = column.DisplayIndex,
                        Width = column.Width,
                        Visible = column.Visible
                    };

                    settings[column.Name] = state;
                    changed = true;
                    continue;
                }

                bool isFill =
                    column.InheritedAutoSizeMode ==
                    DataGridViewAutoSizeColumnMode.Fill;

                if (state.DisplayIndex != column.DisplayIndex)
                {
                    state.DisplayIndex = column.DisplayIndex;
                    changed = true;
                }

                if (!isFill &&
                    column.Width >= MinRestoredWidth &&
                    state.Width != column.Width)
                {
                    state.Width = Math.Min(
                        column.Width,
                        MaxRestoredWidth);
                    changed = true;
                }


                if (column is not DataGridViewImageColumn &&
                    column is not DataGridViewButtonColumn &&
                    state.Visible != column.Visible)
                {
                    state.Visible = column.Visible;
                    changed = true;
                }
            }

            if (changed)
            {
                appSettings.QueueSave();
            }
        }

        public static bool IsColumnVisible(
            Dictionary<string, ColumnState>? settings,
            string columnName)
        {
            return settings is null ||
                   !settings.TryGetValue(
                       columnName,
                       out ColumnState? state) ||
                   state.Visible;
        }

        public static bool IsIconColumnVisible(
            AppSettings appSettings,
            Dictionary<string, ColumnState>? settings,
            string columnName)
        {
            return appSettings.ShowAppIcons &&
                   IsColumnVisible(settings, columnName);
        }

        private static IEnumerable<DataGridViewColumn> DataColumns(
            DataGridView grid)
        {
            return grid.Columns
                .Cast<DataGridViewColumn>()
                .Where(column =>
                    column is not DataGridViewImageColumn &&
                    column is not DataGridViewButtonColumn);
        }

        private static void EnsureReadableColumn(
            DataGridView grid,
            Dictionary<string, ColumnState> settings)
        {
            if (DataColumns(grid).Any(column => column.Visible))
            {
                return;
            }

            DataGridViewColumn? first =
                DataColumns(grid).FirstOrDefault();

            if (first == null)
            {
                return;
            }

            first.Visible = true;

            if (!settings.TryGetValue(
                    first.Name,
                    out ColumnState? state))
            {
                state = new ColumnState
                {
                    DisplayIndex = first.DisplayIndex,
                    Width = first.Width
                };

                settings[first.Name] = state;
            }

            state.Visible = true;
        }

        private static void UpdateFillColumn(
            DataGridView grid,
            Dictionary<string, ColumnState> settings,
            GridState gridState)
        {
            if (grid.IsDisposed)
            {
                return;
            }

            List<DataGridViewColumn> visible = grid.Columns
                .Cast<DataGridViewColumn>()
                .Where(column => column.Visible)
                .OrderBy(column => column.DisplayIndex)
                .ToList();

            DataGridViewColumn? fillColumn =
                visible.LastOrDefault(column =>
                    gridState.DesignedFillColumns.Contains(column.Name)) ??
                visible.LastOrDefault(column =>
                    column is DataGridViewTextBoxColumn) ??
                visible.LastOrDefault(column =>
                    column is not DataGridViewImageColumn &&
                    column is not DataGridViewButtonColumn);

            foreach (DataGridViewColumn column in grid.Columns)
            {
                if (column == fillColumn ||
                    column.AutoSizeMode !=
                    DataGridViewAutoSizeColumnMode.Fill)
                {
                    continue;
                }

                column.AutoSizeMode =
                    DataGridViewAutoSizeColumnMode.None;

                if (settings.TryGetValue(
                        column.Name,
                        out ColumnState? state) &&
                    state.Width >= MinRestoredWidth)
                {
                    column.Width = Math.Min(
                        state.Width,
                        MaxRestoredWidth);
                }
            }

            if (fillColumn == null ||
                fillColumn.AutoSizeMode ==
                DataGridViewAutoSizeColumnMode.Fill)
            {
                return;
            }

            if (!settings.TryGetValue(
                    fillColumn.Name,
                    out ColumnState? fillState))
            {
                fillState = new ColumnState
                {
                    DisplayIndex = fillColumn.DisplayIndex,
                    Width = fillColumn.Width,
                    Visible = true
                };

                settings[fillColumn.Name] = fillState;
            }
            else if (fillState.Width < MinRestoredWidth)
            {
                fillState.Width = fillColumn.Width;
            }

            fillColumn.AutoSizeMode =
                DataGridViewAutoSizeColumnMode.Fill;
        }

        private static void ConfigureColumnMenu(
            DataGridView grid,
            Dictionary<string, ColumnState> settings,
            AppSettings appSettings,
            GridState gridState)
        {
            if (gridState.ColumnMenu != null)
            {
                return;
            }

            var menu = new ContextMenuStrip();
            gridState.ColumnMenu = menu;

            menu.Items.Add(
                new ToolStripMenuItem("Columns")
                {
                    Enabled = false
                });
            menu.Items.Add(new ToolStripSeparator());

            foreach (DataGridViewColumn column in grid.Columns)
            {
                column.HeaderCell.ContextMenuStrip = menu;

                if (column is DataGridViewButtonColumn)
                {
                    continue;
                }

                string label =
                    string.IsNullOrWhiteSpace(column.HeaderText)
                        ? column is DataGridViewImageColumn
                            ? "Icon"
                            : column.Name
                        : column.HeaderText;

                var item = new ToolStripMenuItem(
                    label.Replace("&", "&&"))
                {
                    Tag = column,
                    CheckOnClick = false
                };

                item.Click += (_, _) =>
                {
                    if (column.Visible &&
                        column is not DataGridViewImageColumn &&
                        DataColumns(grid)
                            .Count(candidate => candidate.Visible) <= 1)
                    {
                        return;
                    }

                    if (!settings.TryGetValue(
                            column.Name,
                            out ColumnState? state))
                    {
                        state = new ColumnState
                        {
                            DisplayIndex = column.DisplayIndex,
                            Width = column.Width,
                            Visible = column.Visible
                        };

                        settings[column.Name] = state;
                    }

                    if (column.AutoSizeMode ==
                            DataGridViewAutoSizeColumnMode.Fill &&
                        column.Width >= MinRestoredWidth &&
                        state.Width < MinRestoredWidth)
                    {
                        state.Width = Math.Min(
                            column.Width,
                            MaxRestoredWidth);
                    }

                    state.Visible = !column.Visible;
                    column.Visible = state.Visible;

                    UpdateFillColumn(grid, settings, gridState);
                    appSettings.QueueSave();
                };

                menu.Items.Add(item);
            }

            menu.Opening += (_, _) =>
            {
                int visibleCount =
                    DataColumns(grid)
                        .Count(column => column.Visible);

                foreach (ToolStripMenuItem item in
                         menu.Items.OfType<ToolStripMenuItem>())
                {
                    if (item.Tag is not DataGridViewColumn column)
                    {
                        continue;
                    }

                    item.Checked = column.Visible;
                    item.Enabled =
                        (!column.Visible ||
                         column is DataGridViewImageColumn ||
                         visibleCount > 1) &&
                        (column is not DataGridViewImageColumn ||
                         appSettings.ShowAppIcons);
                }
            };

            grid.TopLeftHeaderCell.ContextMenuStrip = menu;

            grid.Disposed += (_, _) =>
            {
                menu.Dispose();
                gridState.ColumnMenu = null;
            };
        }
    }
}
