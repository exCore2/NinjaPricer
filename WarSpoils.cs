using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Numerics;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Elements.InventoryElements;
using ExileCore2.Shared.Enums;

namespace NinjaPricer;

public partial class NinjaPricer
{
    private List<CustomItem> _warSpoilsItems = [];
    private readonly Stopwatch _warSpoilsUpdateTimer = Stopwatch.StartNew();
    private const int BestPickBorderThickness = 3;

    //IngameUi field pointing at the war spoils ("Take 1 item") window. ExileCore2 doesn't map it; its
    //WorldMap.ConquerorsSpoilsWindow is a different one, the take-all "Spoils of Battle" window
    private const int WarSpoilsWindowOffset = 0xCF0;
    private const float PanelGap = 10;

    private void ProcessWarSpoilsWindow()
    {
        var settings = Settings.LeagueSpecificSettings;
        try
        {
            if (!settings.ShowWarSpoilsWindowPrices && !settings.ShowWarSpoilsPriceList ||
                GetWarSpoilsWindow() is not { IsVisible: true } window)
            {
                _warSpoilsItems = [];
                return;
            }

            //priced straight away when the window opens, then on the usual update period
            if (_warSpoilsItems.Count == 0 || _warSpoilsUpdateTimer.ElapsedMilliseconds >= Settings.DataSourceSettings.ItemUpdatePeriodMs)
            {
                _warSpoilsUpdateTimer.Restart();
                _warSpoilsItems = FormatItems(GetItemTiles(window));
                GetValue(_warSpoilsItems);
            }

            var items = _warSpoilsItems.Where(x => x.Element is { Address: not 0, IsVisible: true }).ToList();
            if (items.Count == 0) return;

            //take only one: the pick is the single most valuable reward, stacks counted whole
            var bestPick = items.Where(x => x.PriceData.MinChaosValue > 0).MaxBy(x => x.PriceData.MinChaosValue);

            if (settings.ShowWarSpoilsWindowPrices)
            {
                if (Settings.PriceOverlaySettings.Show &&
                    !(Settings.PriceOverlaySettings.DoNotDrawWhileAnItemIsHovered && HoveredItem != null))
                {
                    foreach (var item in items.Where(x => x.PriceData.MinChaosValue > 0))
                    {
                        DrawItemPriceInline(item);
                    }
                }

                if (bestPick != null)
                {
                    Graphics.DrawFrame(bestPick.Element.GetClientRectCache, Settings.VisualPriceSettings.ExtraValuableColor, BestPickBorderThickness);
                }
            }

            if (settings.ShowWarSpoilsPriceList)
            {
                DrawWarSpoilsPanel(window, items, bestPick);
            }
        }
        catch (Exception e)
        {
            if (Settings.DebugSettings.EnableDebugLogging)
            {
                LogMessage("Error in: ProcessWarSpoilsWindow.", 5, Color.Red);
                LogMessage(e.ToString(), 5, Color.Orange);
            }
        }
    }

    private Element GetWarSpoilsWindow()
    {
        var ui = GameController.IngameState.IngameUi;
        var window = ui.ReadObjectAt<Element>(WarSpoilsWindowOffset);
        //the window is a direct child of IngameUi; anything else means a game patch moved the field
        return window is { Address: not 0 } && window.Parent?.Address == ui.Address ? window : null;
    }

    private static bool IsItemTile(Element element) => element.Type == ElementType.InventoryItem;

    private static List<NormalInventoryItem> GetItemTiles(Element container) =>
        VisibleDescendants(container, 500)
            .Where(IsItemTile)
            .Select(x => x.AsObject<NormalInventoryItem>())
            .Where(x => x.Item is { Address: not 0 })
            .ToList();

    /// <summary>
    /// An element's children read straight from memory; Element.Children is cached and can go stale while a window rebuilds
    /// </summary>
    private static IEnumerable<Element> LiveChildren(Element element) =>
        Enumerable.Range(0, (int)Math.Clamp(element.ChildCount, 0, 10000)).Select(element.GetChildAtIndex).Where(x => x is { Address: not 0 });

    /// <summary>
    /// Visible descendants, depth first. Item tiles aren't descended into
    /// </summary>
    private static IEnumerable<Element> VisibleDescendants(Element root, int maxNodes)
    {
        var stack = new Stack<Element>();
        stack.Push(root);
        var visited = 0;
        while (stack.Count > 0 && visited < maxNodes)
        {
            var element = stack.Pop();
            visited++;
            if (element != root)
            {
                yield return element;
                if (IsItemTile(element)) continue;
            }

            foreach (var child in LiveChildren(element).Where(x => x.IsVisibleLocal).Reverse())
            {
                stack.Push(child);
            }
        }
    }

    private void DrawWarSpoilsPanel(Element window, List<CustomItem> items, CustomItem bestPick)
    {
        var visual = Settings.VisualPriceSettings;
        var digits = Settings.VisualPriceSettings.SignificantDigits.Value;
        var maxFractionalValue = Settings.VisualPriceSettings.MaximalValueForFractionalDisplay;
        var unit = Settings.VisualPriceSettings.ShowPricesInChaos ? "c" : "ex";

        var rows = items
            .OrderByDescending(x => x.PriceData.MinChaosValue)
            .Select(x =>
            {
                var value = x.PriceData.MinChaosValue;
                var divines = DivinePrice > 0 ? value / DivinePrice : 0;
                return new SummaryRow([
                        x.ToString(),
                        x.CurrencyInfo.StackSize > 1 ? $"x{x.CurrencyInfo.StackSize}" : "",
                        value > 0 ? $"{ConvertToVisual(value).FormatNumber(digits, maxFractionalValue)}{unit}" : "?",
                        divines >= 0.1 ? $"{divines.FormatNumber(2)}d" : "",
                    ],
                    x == bestPick ? visual.ExtraValuableColor.Value :
                    value <= 0 ? Color.Gray : null);
            })
            .ToList();

        DrawSummaryPanel("War Spoils (take one)", rows, size => PlaceBesideWindow(window, size),
            visual.BackgroundColor, visual.FontColor);
    }

    private Vector2 PlaceBesideWindow(Element window, Vector2 size)
    {
        var windowRect = window.GetClientRectCache;
        var x = windowRect.Right + PanelGap;
        var y = windowRect.Top;

        //a window that fills the screen would push the panel off the edge, so keep it visible
        var screen = GameController.Window.GetWindowRectangleTimeCache;
        return new Vector2(
            Math.Clamp(x, 0, Math.Max(0, screen.Width - size.X)),
            Math.Clamp(y, 0, Math.Max(0, screen.Height - size.Y)));
    }

    private readonly record struct SummaryRow(string[] Cells, Color? Color = null);

    /// <summary>
    /// Draws a titled table whose first column is left aligned and the rest right aligned.
    /// The placement callback receives the measured panel size so a caller can anchor the panel by its right edge.
    /// </summary>
    private void DrawSummaryPanel(string title, List<SummaryRow> rows, Func<Vector2, Vector2> placePanel,
        Color backgroundColor, Color textColor)
    {
        if (rows.Count == 0) return;

        const float padding = 5f;
        const float columnGap = 10f;
        var titleSize = Graphics.MeasureText(title);
        var lineHeight = titleSize.Y;

        var columnCount = rows.Max(x => x.Cells.Length);
        var columnWidths = Enumerable.Range(0, columnCount)
            .Select(column => rows
                .Where(x => column < x.Cells.Length)
                .Select(x => Graphics.MeasureText(x.Cells[column]).X)
                .DefaultIfEmpty(0)
                .Max())
            .ToArray();
        //empty columns (no stacks, no divine-worthy items) shouldn't leave a gap
        var gapCount = columnWidths.Count(w => w > 0) - 1;
        var tableWidth = columnWidths.Sum() + columnGap * Math.Max(0, gapCount);

        var width = Math.Max(titleSize.X, tableWidth) + padding * 2;
        var height = lineHeight * (rows.Count + 1) + padding * 2;
        var origin = placePanel(new Vector2(width, height));

        Graphics.DrawBox(origin, origin + new Vector2(width, height), backgroundColor);
        Graphics.DrawText(title, origin + new Vector2(padding, padding), textColor);

        //right aligned columns hug the panel's right edge, so a wide title doesn't leave a gap in the middle of the table
        var columnRights = new float[columnCount];
        var right = width - padding;
        for (var column = columnCount - 1; column > 0; column--)
        {
            columnRights[column] = right;
            if (columnWidths[column] > 0) right -= columnWidths[column] + columnGap;
        }

        var rowY = padding + lineHeight;
        foreach (var row in rows)
        {
            var color = row.Color ?? textColor;
            Graphics.DrawText(row.Cells[0], origin + new Vector2(padding, rowY), color);
            for (var column = 1; column < row.Cells.Length; column++)
            {
                Graphics.DrawText(row.Cells[column], origin + new Vector2(columnRights[column], rowY), color, FontAlign.Right);
            }

            rowY += lineHeight;
        }
    }
}
