using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using ModelContextProtocol;

namespace CsiMcp;

internal static class SlabStoryDialog
{
    private const string DialogTitle = "Select Stories for Slab Design";
    private const uint LB_GETCOUNT = 0x018B, LB_GETTEXTLEN = 0x018A, LB_GETTEXT = 0x0189;
    private const uint LB_SETSEL = 0x0185, LB_GETSEL = 0x0187, BM_CLICK = 0x00F5;
    private delegate bool Visitor(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visitor visit, nint data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint window, Visitor visit, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")] private static extern nint ReadText(nint window, uint message, nint index, StringBuilder text);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);

    public static string[] Configure(int processId, string[]? stories)
    {
        if (processId == 0) throw new McpException("slab_dialog_failed: Cannot identify the ETABS process for slab story selection.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        // An accessibility provider may block Invoke until the modal dialog closes.
        // Only the worker touches the picker, and all CSI API calls stay on their STA.
        var picker = Task.Run(() => Choose(processId, stories, timeout.Token));
        try
        {
            nint main = FindWindow(processId, title => title.StartsWith("ETABS ", StringComparison.Ordinal) && title.Contains(" - "));
            if (main == 0) throw new McpException("slab_dialog_failed: Could not find the owned ETABS main window.");
            var menu = AutomationElement.FromHandle(main);
            foreach (string name in new[] { "Design", "Concrete Slab Design", "Select Stories for Design..." })
            {
                var condition = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                    new PropertyCondition(AutomationElement.NameProperty, name));
                menu = menu.FindFirst(TreeScope.Descendants, condition)
                    ?? throw new McpException($"slab_dialog_failed: ETABS menu item '{name}' is unavailable.");
                if (!menu.Current.IsEnabled) throw new McpException($"slab_dialog_failed: ETABS has disabled '{name}' for this model.");
                if (name == "Select Stories for Design...")
                    ((InvokePattern)menu.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                else
                    ((ExpandCollapsePattern)menu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            }
            return picker.GetAwaiter().GetResult();
        }
        finally
        {
            timeout.Cancel();
            // The worker must finish before the session can service another call.
            try { picker.GetAwaiter().GetResult(); } catch (Exception) when (picker.IsFaulted || picker.IsCanceled) { }
        }
    }

    private static nint FindWindow(int processId, Func<string,bool> matches)
    {
        nint found = 0;
        EnumWindows((h, _) => {
            if (GetWindowThreadProcessId(h, out int owner) == 0 || owner != processId || !matches(Text(h))) return true;
            found = h;
            return false;
        }, 0);
        return found;
    }

    internal static string[] Choose(int processId, string[]? stories, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            nint dialog = FindWindow(processId, title => title == DialogTitle);
            if (dialog != 0 && TryChoose(dialog, stories) is { } previous)
            {
                // The click is posted so ETABS can leave its modal loop. Wait for it to
                // finish handling OK before making an API call against the model.
                while (IsWindowVisible(dialog) && !stop.IsCancellationRequested) stop.WaitHandle.WaitOne(40);
                if (!stop.IsCancellationRequested) return previous;
            }
            stop.WaitHandle.WaitOne(80);
        }
        throw new McpException("slab_dialog_failed: Timed out confirming the ETABS slab story selection.");
    }

    private static string Text(nint h, bool className = false)
    {
        var text = new StringBuilder(256);
        int length = className ? GetClassName(h, text, text.Capacity) : GetWindowText(h, text, text.Capacity);
        return length > 0 ? text.ToString() : string.Empty;
    }

    private static string[]? TryChoose(nint dialog, string[]? stories)
    {
        nint list = 0, ok = 0, cancel = 0;
        EnumChildWindows(dialog, (h, _) => {
            string type = Text(h, className: true);
            if (type.StartsWith("WindowsForms10.ListBox.", StringComparison.Ordinal)) list = h;
            else if (type.StartsWith("WindowsForms10.Button.", StringComparison.Ordinal))
            {
                switch (Text(h)) { case "OK": ok = h; break; case "Cancel": cancel = h; break; }
            }
            return true;
        }, 0);
        // EnumWindows can see a dialog while WinForms is still creating its children.
        if (list == 0 || ok == 0 || cancel == 0) return null;
        int count = (int)SendMessage(list, LB_GETCOUNT, 0, 0);
        if (count <= 0) return null;
        try
        {
            var names = new string[count];
            var previous = new List<string>();
            for (int i = 0; i < count; i++)
            {
                int length = (int)SendMessage(list, LB_GETTEXTLEN, i, 0);
                if (length < 0) throw new McpException("slab_dialog_failed: Could not read the ETABS story list.");
                var name = new StringBuilder(length + 1);
                if (ReadText(list, LB_GETTEXT, i, name) < 0) throw new McpException("slab_dialog_failed: Could not read an ETABS story name.");
                names[i] = name.ToString();
                nint selected = SendMessage(list, LB_GETSEL, i, 0);
                if (selected < 0) throw new McpException("slab_dialog_failed: Could not read the previous ETABS story selection.");
                if (selected != 0) previous.Add(names[i]);
            }
            bool[] wanted = MatchStories(stories, names);
            for (int i = 0; i < count; i++)
                if (SendMessage(list, LB_SETSEL, wanted[i] ? 1 : 0, i) < 0)
                    throw new McpException("slab_dialog_failed: ETABS could not apply the slab story selection.");
            // LB_SETSEL changes the native selection without raising WinForms' selection event.
            const uint WM_COMMAND = 0x0111;
            const int LBN_SELCHANGE = 1;
            SendMessage(GetParent(list), WM_COMMAND, (GetDlgCtrlID(list) & 0xffff) | (LBN_SELCHANGE << 16), list);
            for (int i = 0; i < count; i++)
                if (SendMessage(list, LB_GETSEL, i, 0) != (wanted[i] ? 1 : 0))
                    throw new McpException("slab_dialog_failed: ETABS did not retain the requested slab story selection.");
            if (!PostMessageW(ok, BM_CLICK, 0, 0)) throw new McpException("slab_dialog_failed: Could not confirm the ETABS slab dialog.");
            return previous.ToArray();
        }
        catch
        {
            PostMessageW(cancel, BM_CLICK, 0, 0);
            throw;
        }
    }

    internal static bool[] MatchStories(string[]? requested, string[] eligible)
    {
        if (requested == null) return eligible.Select(_ => true).ToArray();
        var unknown = requested.Except(eligible, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0) throw new McpException($"unknown_object: Unknown or ineligible slab stories: {string.Join(", ", unknown)}. Eligible stories: {string.Join(", ", eligible)}.");
        return eligible.Select(name => requested.Contains(name, StringComparer.Ordinal)).ToArray();
    }
}
