namespace CX.Framework;

public static partial class General
{
    /// <summary>/settings is registered whatever general.commands says; About names whose work the copy carries, and only then.
    /// Oracle: the command's literal name; a credit of the check's own.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "General.SelfCheck");
        check.Expect(CommandRegistry.Global.Knows("/settings"), "/settings dispatches regardless of general.commands");
        Func<string?>? was = Product.Credit;
        Product.Credit = static () => "with a part of theirs";
        bool named = Product.About().EndsWith("\nwith a part of theirs", StringComparison.Ordinal);
        Product.Credit = static () => null;
        string without = Product.About();
        Product.Credit = was;
        check.Expect(named && !without.Contains("theirs", StringComparison.Ordinal) && !without.EndsWith('\n'), $"About ends with the credit while there is one ({named}; {without})");
        log.Info(check.Ok ? "General.SelfCheck: passed" : "General.SelfCheck: FAILED");
    }
}
