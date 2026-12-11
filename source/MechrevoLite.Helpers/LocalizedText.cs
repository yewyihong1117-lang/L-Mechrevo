using System;
using System.Globalization;

namespace MechrevoLite;

/// <summary>
/// Core 层（source/MechrevoLite.*）里会显示到界面上的文案：Core 不引用 WpfP0，
/// 所以这里用与 <c>WpfStrings.L</c> 相同的判定口径就地选中/英，Global（英文）与
/// CN（中文）构建都能原生显示，不落 .resx。
/// 只用于用户可见的状态/提示文案；日志与内部标识保持中文原样。
/// </summary>
internal static class LocalizedText
{
    /// <summary>当前界面语言是否中文（zh、zh-CN、zh-Hans 等）。</summary>
    internal static bool IsChinese
        => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    /// <summary>中文界面返回中文，其余语言返回英文。</summary>
    internal static string T(string zh, string en) => IsChinese ? zh : en;

    /// <summary>中文界面返回中文，其余语言返回英文，再按当前区域格式化占位符。</summary>
    internal static string T(string zh, string en, params object[] args)
        => string.Format(IsChinese ? zh : en, args);
}
