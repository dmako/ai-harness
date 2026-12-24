using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class CloneContractsTests
{
    private static CloneFunction[] Functions(params string[] names) =>
        names
            .Select(
                (name, index) =>
                    new CloneFunction
                    {
                        Path = "p.go",
                        Name = name,
                        Line = index + 1,
                    }
            )
            .ToArray();

    private static CloneBranch Branch(string path, params string[] choices) =>
        new(path, 1, choices, choices.Select(choice => (IReadOnlyList<string>)[choice]).ToArray());

    private static string[] Found(CloneFunction[] functions, params CloneBranch[] branches) =>
        CloneContracts
            .Find(functions, branches)
            .Select(contract =>
                string.Join(',', contract.Variants)
                + " | "
                + string.Join(
                    ',',
                    contract.Operations.Select(operation =>
                        operation.Stem + "=" + string.Join('+', operation.Functions.Select(f => f.Name))
                    )
                )
                + " | "
                + string.Join(',', contract.Branches?.Select(branch => branch.Path) ?? ["-"])
            )
            .ToArray();

    [Fact]
    public void ThreeClosedOperationsNeedNoBranchAndTwoNeedOne()
    {
        var three = Functions("loadGithub", "loadGitlab", "saveGithub", "saveGitlab", "sendGithub", "sendGitlab");
        Found(three)
            .Should()
            .Equal(
                "github,gitlab | load*=loadGithub+loadGitlab,save*=saveGithub+saveGitlab,send*=sendGithub+sendGitlab | -"
            );
        var two = three.Take(4).ToArray();
        Found(two).Should().BeEmpty();
        Found(two, Branch("one.go", "github", "gitlab"))
            .Should()
            .Equal("github,gitlab | load*=loadGithub+loadGitlab,save*=saveGithub+saveGitlab | one.go");
        var one = three.Take(2).ToArray();
        Found(one, Branch("one.go", "github", "gitlab")).Should().BeEmpty();
        Found(one, Branch("one.go", "github", "gitlab"), Branch("two.go", "github", "gitlab"))
            .Should()
            .Equal("github,gitlab | load*=loadGithub+loadGitlab | one.go,two.go");
    }

    [Fact]
    public void OneWordBranchesAreEvidenceOnlyBesideAnOperation()
    {
        var functions = Functions("loadGithub", "loadGitlab", "saveGithub", "saveGitlab");
        Found(
                functions,
                Branch("one.go", "github", "gitlab"),
                Branch("half.go", "github"),
                new(
                    "many.go",
                    1,
                    ["github"],
                    [
                        ["github"],
                        ["x"],
                        ["y"],
                    ]
                )
            )
            .Should()
            .Equal("github,gitlab | load*=loadGithub+loadGitlab,save*=saveGithub+saveGitlab | one.go,half.go");
    }

    [Fact]
    public void AVariantWithMorePartnersThanOneIsOpenAndALargerSetReplacesItsParts()
    {
        var open = Functions(
            "loadRed",
            "loadBlue",
            "saveRed",
            "saveBlue",
            "sendRed",
            "sendBlue",
            "addRed",
            "addLime",
            "copyRed",
            "copyLime",
            "findRed",
            "findPink",
            "joinRed",
            "joinPink"
        );
        Found(open).Should().BeEmpty();
        var larger = Functions(
            "loadRed",
            "loadBlue",
            "loadLime",
            "saveRed",
            "saveBlue",
            "saveLime",
            "sendRed",
            "sendBlue",
            "sendLime"
        );
        Found(larger, Branch("one.go", "red", "blue"))
            .Should()
            .Equal(
                "blue,lime,red | load*=loadRed+loadBlue+loadLime,save*=saveRed+saveBlue+saveLime,send*=sendRed+sendBlue+sendLime | one.go"
            );
    }
}
