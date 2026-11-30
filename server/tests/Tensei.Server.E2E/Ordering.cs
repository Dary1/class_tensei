using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestCaseOrderer("Tensei.Server.E2E.AlphabeticalOrderer", "Tensei.Server.E2E")]

namespace Tensei.Server.E2E;

/// <summary>E2E steps build on each other (a class that plays through the semester): run them in name order.</summary>
public sealed class AlphabeticalOrderer : ITestCaseOrderer
{
    public IEnumerable<TTestCase> OrderTestCases<TTestCase>(IEnumerable<TTestCase> testCases) where TTestCase : ITestCase =>
        testCases.OrderBy(t => t.TestMethod.Method.Name, StringComparer.Ordinal);
}
