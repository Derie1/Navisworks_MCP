// =============================================================================
//  ClashRenameHandlers.cs — rename clash tests and clash groups in place
// =============================================================================
//  /clash/rename   one test (test_name + new_name), one group of a test
//                  (test_name + group_name + new_name), or a text replaced in
//                  the names of many tests (find + replace, optionally their
//                  groups too); dry_run lists the changes without making them
//
//  TestsEditDisplayName renames the item itself: results, groups, statuses,
//  comments and the run history stay, unlike deleting and re-creating a test.
//  Items are re-resolved through SavedItemReference before each edit.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;

namespace NavisworksMcpAddin
{
    internal static partial class Handlers
    {
        private sealed class RenamePlan
        {
            public SavedItemReference Ref;
            public string Kind;      // "test" | "group"
            public string Test;      // the test (for a group: its test)
            public string OldName, NewName;
        }

        public static object ClashRename(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            DocumentClash dc = doc.GetClash();
            bool dryRun = GetBool(body, "dry_run", false);
            string testName = GetString(body, "test_name", null);
            string groupName = GetString(body, "group_name", null);
            string newName = GetString(body, "new_name", null);
            string find = GetString(body, "find", null);
            string replace = GetString(body, "replace", null);

            var plan = new List<RenamePlan>();
            if (!string.IsNullOrEmpty(find))
            {
                if (replace == null) throw new ArgumentException("replace is required with find (may be empty)");
                if (!string.IsNullOrEmpty(newName)) throw new ArgumentException("pass new_name or find + replace, not both");
                bool ignoreCase = GetBool(body, "ignore_case", false);
                bool groups = GetBool(body, "include_groups", false);
                List<string> only = GetStringList(body, "test_names");
                var rx = new Regex(Regex.Escape(find), ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);

                foreach (ClashTest t in EnumerateClashTests(dc.TestsData.Value.TestsRoot))
                {
                    if (only.Count > 0 && !only.Any(n => string.Equals(n, t.DisplayName, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (rx.IsMatch(t.DisplayName ?? ""))
                        plan.Add(new RenamePlan { Ref = dc.TestsData.CreateReference(t), Kind = "test", Test = t.DisplayName,
                                                  OldName = t.DisplayName, NewName = rx.Replace(t.DisplayName, replace.Replace("$", "$$")) });
                    if (!groups) continue;
                    foreach (SavedItem child in t.Children)
                    {
                        if (child is ClashResultGroup g && rx.IsMatch(g.DisplayName ?? ""))
                            plan.Add(new RenamePlan { Ref = dc.TestsData.CreateReference(g), Kind = "group", Test = t.DisplayName,
                                                      OldName = g.DisplayName, NewName = rx.Replace(g.DisplayName, replace.Replace("$", "$$")) });
                    }
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(testName)) throw new ArgumentException("test_name is required (or find + replace)");
                if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("new_name is required");
                var test = (ClashTest)dc.TestsData.ResolveReference(RequireTestRef(dc, testName));
                if (string.IsNullOrWhiteSpace(groupName))
                {
                    plan.Add(new RenamePlan { Ref = dc.TestsData.CreateReference(test), Kind = "test", Test = test.DisplayName,
                                              OldName = test.DisplayName, NewName = newName.Trim() });
                }
                else
                {
                    ClashResultGroup g = test.Children.OfType<ClashResultGroup>().FirstOrDefault(x =>
                        string.Equals(x.DisplayName, groupName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"group '{groupName}' not found in '{test.DisplayName}'");
                    plan.Add(new RenamePlan { Ref = dc.TestsData.CreateReference(g), Kind = "group", Test = test.DisplayName,
                                              OldName = g.DisplayName, NewName = newName.Trim() });
                }
            }

            plan.RemoveAll(p => p.NewName == p.OldName);
            CheckRenameConflicts(dc, plan);

            if (!dryRun)
            {
                foreach (RenamePlan p in plan)
                {
                    SavedItem item = dc.TestsData.ResolveReference(p.Ref)
                        ?? throw new InvalidOperationException($"{p.Kind} '{p.OldName}' disappeared while renaming");
                    dc.TestsData.TestsEditDisplayName(item, p.NewName);
                }
            }

            return new
            {
                dryRun,
                renamed = dryRun ? 0 : plan.Count,
                changes = plan.Select(p => new { kind = p.Kind, test = p.Test, from = p.OldName, to = p.NewName }).ToList()
            };
        }

        // No empty names; no two tests with one name; no two groups of a test
        // with one name — Navisworks allows it, but then names stop identifying
        // tests and groups for every other tool.
        private static void CheckRenameConflicts(DocumentClash dc, List<RenamePlan> plan)
        {
            foreach (RenamePlan p in plan)
            {
                if (string.IsNullOrWhiteSpace(p.NewName))
                    throw new ArgumentException($"the new name of {p.Kind} '{p.OldName}' would be empty");
            }

            var tests = EnumerateClashTests(dc.TestsData.Value.TestsRoot).ToList();
            var renamedTests = plan.Where(p => p.Kind == "test").ToDictionary(p => p.OldName, p => p.NewName, StringComparer.OrdinalIgnoreCase);
            var finalTestNames = tests.Select(t => renamedTests.TryGetValue(t.DisplayName, out string n) ? n : t.DisplayName).ToList();
            var dupTests = finalTestNames.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dupTests.Count > 0)
                throw new InvalidOperationException("after renaming several clash tests would be named: " + string.Join(", ", dupTests));

            foreach (var byTest in plan.Where(p => p.Kind == "group").GroupBy(p => p.Test, StringComparer.OrdinalIgnoreCase))
            {
                ClashTest t = tests.First(x => string.Equals(x.DisplayName, byTest.Key, StringComparison.OrdinalIgnoreCase));
                var renamed = byTest.ToDictionary(p => p.OldName, p => p.NewName, StringComparer.OrdinalIgnoreCase);
                var final = t.Children.OfType<ClashResultGroup>()
                    .Select(g => renamed.TryGetValue(g.DisplayName, out string n) ? n : g.DisplayName).ToList();
                var dup = final.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
                if (dup.Count > 0)
                    throw new InvalidOperationException($"after renaming several groups of '{t.DisplayName}' would be named: " + string.Join(", ", dup));
            }
        }
    }
}
