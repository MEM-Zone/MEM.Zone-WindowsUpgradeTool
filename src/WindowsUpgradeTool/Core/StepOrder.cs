using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public static class StepOrder
    {
        /// <summary>The plan, with the steps that ran but aren't in it (the plan was refined, or never named them) right after the one they followed.</summary>
        public static List<string> Merge(IList<string> ran, IList<string> plan)
        {
            var steps = plan?.ToList() ?? new List<string>();
            for (int i = 0; i < ran.Count; i++)
                if (!steps.Contains(ran[i])) steps.Insert(i == 0 ? 0 : steps.IndexOf(ran[i - 1]) + 1, ran[i]);
            return steps;
        }
    }
}
