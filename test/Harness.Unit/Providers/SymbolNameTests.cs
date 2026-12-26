using AwesomeAssertions;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>
/// Which of the symbols a server lists a name stands for (TASK-0322): full and own names as Darylmcd.RoslynMcp 5.5.0's
/// symbol_search wrote them for these shapes.
/// </summary>
public sealed class SymbolNameTests
{
    [Theory]
    // a member, a type and a nested type by their last segments
    [InlineData("Go", "Odd.Shapes.IThing.Go()", "Go", "Short")]
    [InlineData("IThing.Go", "Odd.Shapes.IThing.Go()", "Go", "Short")]
    [InlineData("Odd.Shapes.IThing.Go", "Odd.Shapes.IThing.Go()", "Go", "Exact")]
    [InlineData("Go(int)", "Odd.Shapes.IThing.Go()", "Go", "Short")]
    [InlineData("global::Odd.Shapes.IThing.Go", "Odd.Shapes.IThing.Go()", "Go", "Full")]
    [InlineData("Thing", "Odd.Shapes.Thing", "Thing", "Short")]
    [InlineData("Inner.Deep", "Odd.Shapes.Box<T>.Inner.Deep((int A, string B), System.Func<int>)", "Deep", "Short")]
    // generic types and methods, with and without type arguments, and as metadata writes them
    [InlineData("Box.Put", "Odd.Shapes.Box<T>.Put<U>(T, U)", "Put", "Short")]
    [InlineData("Box<int>.Put", "Odd.Shapes.Box<T>.Put(T)", "Put", "Short")]
    [InlineData("Odd.Shapes.Box`1.Put", "Odd.Shapes.Box<T>.Put(T)", "Put", "Full")]
    [InlineData("Odd.Shapes.Box`1+Inner.Deep", "Odd.Shapes.Box<T>.Inner.Deep()", "Deep", "Full")]
    [InlineData("Odd.Shapes.Box<T>.Put", "Odd.Shapes.Box<T>.Put(T)", "Put", "Exact")]
    // an explicit interface member is its type's, not a second one of the interface's
    [InlineData("Thing.Go", "Odd.Shapes.Thing.Odd.Shapes.IThing.Go()", "Odd.Shapes.IThing.Go", "Short")]
    [InlineData("IThing.Go", "Odd.Shapes.Thing.Odd.Shapes.IThing.Go()", "Odd.Shapes.IThing.Go", "None")]
    [InlineData(
        "Odd.Shapes.Thing.Odd.Shapes.IThing.Go",
        "Odd.Shapes.Thing.Odd.Shapes.IThing.Go()",
        "Odd.Shapes.IThing.Go",
        "Exact"
    )]
    // a constructor only when it is asked for: Type alone is the type
    [InlineData("Thing", "Odd.Shapes.Thing.Thing(int)", ".ctor", "None")]
    [InlineData("Thing.Thing", "Odd.Shapes.Thing.Thing(int)", ".ctor", "Short")]
    [InlineData("Thing..ctor", "Odd.Shapes.Thing.Thing(int)", ".ctor", "Short")]
    [InlineData("Same.Same", "Same.Same", "Same", "Exact")]
    // what the search finds by a part, another case, or an accessor
    [InlineData("Go", "Odd.Shapes.Category.Good()", "Good", "None")]
    [InlineData("go", "Odd.Shapes.IThing.Go()", "Go", "None")]
    [InlineData("hing.Go", "Odd.Shapes.IThing.Go()", "Go", "None")]
    [InlineData("Value", "Odd.Shapes.IThing.Value.get", "get_Value", "None")]
    public void ANameFitsTheSymbolsItsSegmentsEnd(string name, string qualified, string own, string fit) =>
        new SymbolName(name).Of(qualified, own).ToString().Should().Be(fit);

    [Theory]
    [InlineData("Box<List<int>>.Put(int, string)", "Box.Put")]
    [InlineData("Thing.Thing", "Thing.Thing|Thing")]
    [InlineData("Thing..ctor", "Thing.Thing|Thing")]
    [InlineData(
        "Odd.Shapes.Thing.System.IDisposable.Dispose",
        "Odd.Shapes.Thing.System.IDisposable.Dispose|Odd.Shapes.Thing|Odd.Shapes"
    )]
    [InlineData("Odd.Shapes.Thing.Go", "Odd.Shapes.Thing.Go")]
    public void ASearchFindsConstructorsAndExplicitMembersAmongTheirTypesMembers(string name, string searches) =>
        new SymbolName(name).Searches().Should().Equal(searches.Split('|'));
}
