using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CodexUsageOverlay
{
    internal sealed class ActiveSession
    {
        private const int ElementDescendants = 4;
        private const int ControlType = 30003;
        private const int Name = 30005;
        private const int AutomationId = 30011;
        private const int IsOffscreen = 30022;
        private const int Value = 30045;
        private const int LegacyValue = 30093;
        private const int AriaProperties = 30102;
        private const int Button = 50000;
        private const int Hyperlink = 50005;
        private const int ListItem = 50007;
        private const int Group = 50026;
        private const int MatchSubstring = 2;

        private static readonly Regex LocalRoute = new Regex(
            @"(?:^|[/:#])local/(?<id>[0-9a-fA-F-]{36})(?:[/?#]|$)",
            RegexOptions.CultureInvariant);

        private readonly IAutomation automation;
        private readonly ICondition currentPage;

        internal ActiveSession()
        {
            var clsid = new Guid("e22ad333-b25f-460c-83d0-0581107395c9");
            automation = (IAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true));
            currentPage = automation.CreatePropertyConditionEx(AriaProperties, "current=page", MatchSubstring);
        }

        internal Session Read(IntPtr hwnd, SessionIndex index)
        {
            var ids = new List<Guid>();
            var titles = new List<string>();
            IElement root = automation.ElementFromHandle(hwnd);
            try
            {
                IElementArray pages = root.FindAll(ElementDescendants, currentPage);
                try
                {
                    int length = pages.GetLength();
                    for (int i = 0; i < length; i++)
                    {
                        IElement page = pages.GetElement(i);
                        try { InspectPage(page, ids, titles); }
                        finally { Marshal.ReleaseComObject(page); }
                    }
                }
                finally { Marshal.ReleaseComObject(pages); }
            }
            finally { Marshal.ReleaseComObject(root); }

            return index.Find(ids, titles);
        }

        private void InspectPage(IElement page, List<Guid> ids, List<string> titles)
        {
            var offscreen = page.GetCurrentPropertyValue(IsOffscreen);
            if (offscreen is bool && (bool)offscreen)
                return;
            if (!IsCurrentPage(page.GetCurrentPropertyValue(AriaProperties) as string))
                return;

            object type = page.GetCurrentPropertyValue(ControlType);
            if (!(type is int))
                return;
            int control = (int)type;
            if (control != Button && control != Hyperlink && control != ListItem && control != Group)
                return;

            Guid id;
            string value = page.GetCurrentPropertyValue(Value) as string;
            string legacyValue = page.GetCurrentPropertyValue(LegacyValue) as string;
            if (TrySessionId(page.GetCurrentPropertyValue(AutomationId) as string, true, out id) ||
                TrySessionId(value, false, out id) || TrySessionId(legacyValue, false, out id))
            {
                if (!ids.Contains(id))
                    ids.Add(id);
                return;
            }

            // The sidebar exposes local chats as links or groups, depending on the layout.
            // The product navigation also marks its buttons as the current page.
            if ((control == Hyperlink || control == Group) && !HasRoute(value) && !HasRoute(legacyValue))
                AddTitle(titles, page.GetCurrentPropertyValue(Name) as string);
        }

        internal static bool IsCurrentPage(string aria)
        {
            return aria != null && Array.IndexOf(aria.Split(';'), "current=page") >= 0;
        }

        internal static bool TrySessionId(string value, bool allowBareId, out Guid id)
        {
            id = Guid.Empty;
            if (String.IsNullOrEmpty(value))
                return false;
            if (allowBareId && Guid.TryParseExact(value, "D", out id))
                return true;
            Match match = LocalRoute.Match(value);
            return match.Success && Guid.TryParseExact(match.Groups["id"].Value, "D", out id);
        }

        private static void AddTitle(List<string> titles, string candidate)
        {
            if (String.IsNullOrWhiteSpace(candidate))
                return;
            string title = candidate.Trim();
            if (!titles.Contains(title))
                titles.Add(title);
        }

        private static bool HasRoute(string value)
        {
            if (String.IsNullOrEmpty(value))
                return false;
            Uri uri;
            return value.StartsWith("/", StringComparison.Ordinal) ||
                (Uri.TryCreate(value, UriKind.Absolute, out uri) && !String.IsNullOrEmpty(uri.Host));
        }

        // IUnknown ABI order follows UIAutomationClient.h. Unused methods reserve their slots.
        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAutomation
        {
            void CompareElements();
            void CompareRuntimeIds();
            void GetRootElement();
            IElement ElementFromHandle(IntPtr hwnd);
            void ElementFromPoint();
            void GetFocusedElement();
            void GetRootElementBuildCache();
            void ElementFromHandleBuildCache();
            void ElementFromPointBuildCache();
            void GetFocusedElementBuildCache();
            void CreateTreeWalker();
            void GetControlViewWalker();
            void GetContentViewWalker();
            void GetRawViewWalker();
            void GetRawViewCondition();
            void GetControlViewCondition();
            void GetContentViewCondition();
            void CreateCacheRequest();
            void CreateTrueCondition();
            void CreateFalseCondition();
            void CreatePropertyCondition();
            ICondition CreatePropertyConditionEx(int id, [MarshalAs(UnmanagedType.Struct)] object value, int flags);
        }

        [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICondition { }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IElement
        {
            void UnusedSetFocus();
            void GetRuntimeId();
            void FindFirst();
            IElementArray FindAll(int scope, ICondition condition);
            void FindFirstBuildCache();
            void FindAllBuildCache();
            void BuildUpdatedCache();
            [return: MarshalAs(UnmanagedType.Struct)]
            object GetCurrentPropertyValue(int id);
        }

        [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IElementArray
        {
            int GetLength();
            IElement GetElement(int index);
        }
    }
}
