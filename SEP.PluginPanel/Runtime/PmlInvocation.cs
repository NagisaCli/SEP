using System.Collections.Generic;

namespace SEP.PluginPanel
{
    /// <summary>PML2 expressions require macro parsing even when the action contains only one line.</summary>
    public static class PmlInvocation
    {
        public static bool RequiresMacro(IReadOnlyList<string> lines) => lines.Count > 1 || (lines.Count == 1 && lines[0].Contains("!"));
    }
}
