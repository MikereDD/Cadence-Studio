// V1.4a: design-system regression gates for Cadence Studio.
//
//   dotnet run -c Release --project tests/CadenceStudio.VisualDesign.Tests
//   ... -- --lint-only                         pure source lint, no WPF
//   ... -- --update-lint-baseline              rewrite the baseline (review the diff; new sites are "unreviewed")
//   ... -- --dump-effective-resources <file>   effective theme/typography resources for every combination
//   ... -- --dump-effective-styles <file>      XamlWriter snapshot of every global key's effective value
//   ... -- --render-action-sheet <dir>         review PNGs of the button hierarchy in every theme
//   ... -- --header-adoption                   V1.2b responsive header and search geometry (see HeaderAdoptionChecks)

using System.IO;

var failures = 0;
var checks = 0;

void Check(string name, Action test)
{
    checks++;
    try
    {
        test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {exception.Message}");
    }
}

var root = WpfDesignChecks.SourceRoot();

if (args.Length > 0 && args[0] == "--update-lint-baseline")
{
    Console.WriteLine(DesignLint.UpdateBaseline(root, DesignLint.Run(root), (_, _) => "unreviewed"));
    return 0;
}

if (args.Length > 0 && args[0] == "--dump-effective-styles")
{
    WpfDesignChecks.Run(Check, args);
    return failures == 0 ? 0 : 1;
}

if (args.Length > 0 && args[0] == "--render-action-sheet")
{
    WpfDesignChecks.Run(Check, args);
    return failures == 0 ? 0 : 1;
}

if (args.Length > 0 && args[0] == "--render-title-header")
{
    WpfDesignChecks.Run(Check, args);
    return failures == 0 ? 0 : 1;
}

if (args.Length > 0 && args[0] == "--chameleon-validation")
{
    WpfDesignChecks.Run(Check, args);
    Console.WriteLine($"Checks: {checks}  Failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Length > 0 && args[0] == "--header-adoption")
{
    WpfDesignChecks.Run(Check, args);
    Console.WriteLine($"Checks: {checks}  Failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Length > 0 && args[0] == "--dump-effective-resources")
{
    WpfDesignChecks.Run(Check, args);
    return failures == 0 ? 0 : 1;
}

var scan = DesignLint.Run(root);
var baseline = DesignLint.LoadBaseline(root);

Check("Design lint: zero-tolerance rules (thin weights, StaticResource to managed keys, managed-key copies)", () =>
{
    if (scan.ZeroToleranceViolations.Count > 0)
        throw new InvalidOperationException(Environment.NewLine + string.Join(Environment.NewLine, scan.ZeroToleranceViolations.Select(v => "  " + v)));
});

Check("Design lint: every managed key is defined in the global dictionaries", () =>
{
    var missing = scan.ManagedKeys.Where(k => !scan.ManagedKeyGlobalDefinitions.ContainsKey(k)).OrderBy(k => k).ToList();
    if (missing.Count > 0) throw new InvalidOperationException("ThemeManager/TypographyManager write keys no global dictionary defines: " + string.Join(", ", missing));
});

Check("Design lint: intentional managed overrides are exactly the documented CadenceUniversal solids", () =>
{
    var duplicated = scan.ManagedKeyGlobalDefinitions.Where(k => k.Value.Count > 1).Select(k => k.Key).OrderBy(k => k).ToList();
    var documented = DesignLint.IntentionalManagedOverrides.Keys.OrderBy(k => k).ToList();
    if (!duplicated.SequenceEqual(documented))
        throw new InvalidOperationException($"duplicated: [{string.Join(", ", duplicated)}] documented: [{string.Join(", ", documented)}]");
});

Check("Design lint: no new literal, colour, MessageBox or duplicate-key site outside the reviewed baseline", () =>
{
    var problems = DesignLint.Compare(scan, baseline);
    if (problems.Count > 0)
        throw new InvalidOperationException(Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => "  " + p)));
});

Check("Design lint: baseline categories are documented", () =>
{
    var undocumented = baseline.Entries.Select(e => e.Category).Distinct().Where(c => !baseline.Categories.ContainsKey(c)).ToList();
    if (undocumented.Count > 0) throw new InvalidOperationException("undocumented categories: " + string.Join(", ", undocumented));
});

Console.WriteLine("  lint sites: " + string.Join(", ", scan.Ratchet.GroupBy(s => s.Rule).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}")));

if (!args.Contains("--lint-only"))
    WpfDesignChecks.Run(Check, args);

Console.WriteLine($"Checks: {checks}  Failures: {failures}");
return failures == 0 ? 0 : 1;
