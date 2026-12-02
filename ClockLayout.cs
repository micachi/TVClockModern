using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TVClockModern;

/// <summary>
/// 時計のレイアウト(時刻と日付の並べ方)の純粋な計算と組み立て。
/// プリセット(標準 / 日付が上 / 曜日を右 / 斜め日付)と、個別設定の双方を扱う。
/// </summary>
internal static class ClockLayout
{
    // 斜め日付の段差(日付の文字サイズに対する比率)。いったんこの値で固定。
    public const double DiagonalStepX = 0.35; // 1トークンごとの右シフト
    public const double DiagonalStepY = 0.18; // 1トークンごとの下シフト

    public static readonly string[] PresetKeys = { "standard", "dateTop", "weekdayRight", "diagonal" };

    /// <summary>個別設定の値から一致するプリセットを返す(一致しなければ custom)。</summary>
    public static string MatchPreset(string order, string align, string weekday, bool diagonal)
    {
        foreach (var key in PresetKeys)
        {
            var v = PresetValues(key);
            if (v.Order == order && v.Align == align && v.Weekday == weekday && v.Diagonal == diagonal)
                return key;
        }
        return "custom";
    }

    /// <summary>プリセットが表す個別設定の値。</summary>
    public static (string Order, string Align, string Weekday, bool Diagonal) PresetValues(string preset) => preset switch
    {
        "dateTop" => ("dateFirst", "center", "inline", false),
        "weekdayRight" => ("dateFirst", "left", "right", false),
        "diagonal" => ("dateFirst", "center", "inline", true),
        _ => ("timeFirst", "center", "inline", false),
    };

    public static HorizontalAlignment AlignOf(string align) => align switch
    {
        "left" => HorizontalAlignment.Left,
        "right" => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Center,
    };

    /// <summary>
    /// 日付書式から曜日(ddd 以上)を切り離す。
    /// 例: "MM/dd (ddd)" → ("MM/dd", "ddd") / "yyyy年M月d日(ddd)" → ("yyyy年M月d日", "ddd")
    /// 曜日指定が無ければ (format, "")。
    /// </summary>
    public static (string DateFormat, string WeekdayFormat) SplitWeekdayFormat(string? format)
    {
        if (string.IsNullOrEmpty(format)) return ("", "");

        // 3文字以上の d の連続を曜日とみなす(1〜2文字の d は「日」)
        int bestStart = -1, bestLen = 0;
        for (var i = 0; i < format.Length;)
        {
            if (format[i] != 'd' && format[i] != 'D') { i++; continue; }
            var j = i;
            while (j < format.Length && (format[j] == 'd' || format[j] == 'D')) j++;
            var len = j - i;
            if (len >= 3 && len > bestLen) { bestStart = i; bestLen = len; }
            i = j;
        }
        if (bestStart < 0) return (format, "");

        var weekday = format.Substring(bestStart, bestLen);
        var date = format.Remove(bestStart, bestLen);
        date = TrimSeparators(date);
        return (date, weekday);
    }

    /// <summary>前後の区切り括弧・空白・スラッシュ等を落とす(曜日を抜いた跡の掃除)。</summary>
    private static string TrimSeparators(string s)
    {
        const string seps = " \t()（）[]{}<>«»/\\-.,、。・:;";
        return s.Trim(seps.ToCharArray());
    }

    /// <summary>
    /// 日付文字列をトークンへ分割する(英数字の連なり=1トークン、区切り記号の連なり=1トークン)。
    /// 例: "12/01 (火)" → ["12", "/", "01", " (", "火", ")"]
    /// </summary>
    public static List<string> Tokenize(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrEmpty(text)) return tokens;

        var cur = new StringBuilder();
        bool? word = null;
        foreach (var ch in text)
        {
            var isWord = char.IsLetterOrDigit(ch);
            if (word is null) { word = isWord; cur.Append(ch); continue; }
            if (isWord == word) { cur.Append(ch); continue; }
            tokens.Add(cur.ToString());
            cur.Clear();
            cur.Append(ch);
            word = isWord;
        }
        if (cur.Length > 0) tokens.Add(cur.ToString());
        return tokens;
    }

    /// <summary>文字列のインク(実際に描かれる範囲)の外接矩形。縁取りは含めない。</summary>
    public static Rect InkBounds(string? text, FontFamily family, double size, FontWeight weight)
    {
        if (string.IsNullOrEmpty(text) || size <= 0) return Rect.Empty;
        var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal),
            size, Brushes.White, 1.0);
        var geo = ft.BuildGeometry(new Point(0, 0));
        return geo is null ? Rect.Empty : geo.Bounds;
    }

    /// <summary>行の高さ(インクではなく行送り)。</summary>
    public static double LineHeight(string? text, FontFamily family, double size, FontWeight weight)
    {
        if (string.IsNullOrEmpty(text) || size <= 0) return 0;
        var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal),
            size, Brushes.White, 1.0);
        return ft.Height;
    }

    /// <summary>
    /// 斜め日付の総縦幅(段差込みのインク範囲)に曜日のインク縦幅を合わせるレイアウトを返す。
    /// FontSize: 曜日のフォントサイズ / OffsetY: 下端を日付の下端へ合わせる移動量 / BottomMargin: パネル下端の余白。
    /// </summary>
    public static (double FontSize, double OffsetY, double BottomMargin) FitWeekdayTail(
        string? dateText, string? weekdayText, double baseSize, FontFamily family, FontWeight weight)
    {
        var tokens = Tokenize(dateText);
        var dy = baseSize * DiagonalStepY;
        var stepsH = Math.Max(0, tokens.Count - 1) * dy;
        var tokenLine = LineHeight("0", family, baseSize, weight);

        if (tokens.Count == 0 || string.IsNullOrEmpty(weekdayText))
            return (baseSize, stepsH, stepsH);

        // 日付全体のインク範囲(各トークンの段差を加味した union)
        double top = double.MaxValue, bottom = double.MinValue;
        for (var i = 0; i < tokens.Count; i++)
        {
            var b = InkBounds(tokens[i], family, baseSize, weight);
            if (b.IsEmpty) continue;
            top = Math.Min(top, b.Top + i * dy);
            bottom = Math.Max(bottom, b.Bottom + i * dy);
        }
        if (top > bottom) return (baseSize, stepsH, stepsH);

        var span = bottom - top;
        var wb = InkBounds(weekdayText, family, baseSize, weight);
        if (wb.IsEmpty || wb.Height <= 0 || span <= 0) return (baseSize, stepsH, stepsH);

        var fitted = Math.Clamp(baseSize * span / wb.Height, 12, 500);
        var wbFit = InkBounds(weekdayText, family, fitted, weight);
        var offsetY = wbFit.IsEmpty ? 0 : bottom - wbFit.Bottom; // 下端を日付の下端に揃える
        var tailLine = LineHeight(weekdayText, family, fitted, weight);
        var needed = Math.Max(tokenLine + stepsH, offsetY + tailLine);
        var bottomMargin = Math.Max(0, needed - Math.Max(tokenLine, tailLine));
        return (fitted, offsetY, bottomMargin);
    }

    /// <summary>
    /// 時刻・日付・曜日のブロックを、並び順/揃え/曜日の位置に従って1つの要素へ組み立てる。
    /// (斜め日付を使う場合、dateBlock には斜め用のパネルを渡す)
    /// </summary>
    public static FrameworkElement ComposeRows(
        FrameworkElement timeBlock,
        FrameworkElement? dateBlock,
        FrameworkElement? weekdayBlock,
        string order,
        string align,
        string weekdayMode,
        double gap)
    {
        var hAlign = AlignOf(align);

        var timeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = hAlign,
        };
        timeBlock.VerticalAlignment = VerticalAlignment.Bottom;
        timeRow.Children.Add(timeBlock);

        if (weekdayMode == "right" && weekdayBlock is not null)
        {
            weekdayBlock.VerticalAlignment = VerticalAlignment.Bottom;
            weekdayBlock.Margin = new Thickness(gap, 0, 0, Math.Max(0, gap * 0.5));
            timeRow.Children.Add(weekdayBlock);
        }

        var rows = new StackPanel { Orientation = Orientation.Vertical };
        var timeWrapper = new Grid { HorizontalAlignment = hAlign, Margin = new Thickness(0, 0, 0, 2) };
        timeWrapper.Children.Add(timeRow);

        FrameworkElement? dateWrapper = null;
        if (dateBlock is not null)
        {
            var wrapper = new Grid { HorizontalAlignment = hAlign };
            wrapper.Children.Add(dateBlock);
            dateWrapper = wrapper;
        }

        var dateFirst = string.Equals(order, "dateFirst", StringComparison.OrdinalIgnoreCase);
        if (dateFirst && dateWrapper is not null) rows.Children.Add(dateWrapper);
        rows.Children.Add(timeWrapper);
        if (!dateFirst && dateWrapper is not null) rows.Children.Add(dateWrapper);

        return rows;
    }
}
