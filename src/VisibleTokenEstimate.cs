using System;
using System.Globalization;

namespace CodexUsageOverlay
{
    internal static class VisibleTokenEstimate
    {
        // Integer weights measure quarters of an approximate token.
        internal static long CountUnits(string text)
        {
            if (String.IsNullOrWhiteSpace(text))
                return 0;

            long units = 0;
            for (int i = 0; i < text.Length; i++)
            {
                int code = text[i];
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, i);
                if (i + 1 < text.Length && Char.IsSurrogatePair(text, i))
                {
                    code = Char.ConvertToUtf32(text, i);
                    i++;
                }

                if (category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.EnclosingMark ||
                    category == UnicodeCategory.Format || code == '\r')
                    continue;

                if (code <= 127)
                    units += Char.IsLetterOrDigit((char)code) || Char.IsWhiteSpace((char)code) ? 1 : 2;
                else if (code >= 0x3040 && code <= 0x9FFF || code >= 0xAC00 && code <= 0xD7AF ||
                    code >= 0x20000 && code <= 0x323AF)
                    units += 4;
                else if (code >= 0x10000)
                    units += 8;
                else
                    units += category == UnicodeCategory.OtherLetter ? 2 : 4;
            }
            return units;
        }

        internal static long ToTokens(long units)
        {
            return units == 0 ? 0 : Math.Max(1, (units + 2) / 4);
        }
    }
}
