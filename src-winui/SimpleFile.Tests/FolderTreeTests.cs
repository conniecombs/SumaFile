using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class FolderTreeTests
{
    private static TreeNode Node(string path, bool children = true) => new()
    {
        Path = path,
        Name = PathRules.Basename(path),
        HasChildren = children,
    };

    [Fact]
    public async Task ADelayedShareCannotReplaceTheNewRoot()
    {
        var tree = new FolderTreeController();
        var share = new TaskCompletionSource<TreeNode[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = tree.ReadAsync((_, _) => share.Task, @"\\server\share", true, () => { });
        Assert.True(tree.Busy);
        await tree.ReadAsync((_, _) => Task.FromResult<TreeNode[]>([Node(@"D:\Files")]), @"D:\", true, () => { });
        share.SetResult([Node(@"\\server\share\more")]);
        await first;
        Assert.Equal(@"D:\", tree.Root);
        Assert.Equal([@"D:\", @"D:\Files"], tree.Rows.Select(row => row.Path));
        Assert.False(tree.Busy);
    }

    [Fact]
    public async Task CollapseDuringReadKeepsTheBranchClosed()
    {
        var workspace = new ExplorerWorkspace(new FakeExplorerBackend());
        var tree = workspace.FolderTreeController;
        const string child = @"C:\Work";
        await tree.ReadAsync((_, _) => Task.FromResult<TreeNode[]>([Node(child)]), @"C:\", true, () => { });
        workspace.ToggleTreeExpanded(child);
        var late = new TaskCompletionSource<TreeNode[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = tree.ReadAsync((_, _) => late.Task, child, false, () => { });
        workspace.ToggleTreeExpanded(child);
        late.SetResult([Node(@"C:\Work\Late")]);
        await opening;
        Assert.Equal(2, tree.Rows.Count);
        Assert.False(tree.IsExpanded(child));
        Assert.False(tree.Busy);
    }

    [Fact]
    public async Task AnEmptyShareBranchLosesItsSpeculativeExpander()
    {
        var workspace = new ExplorerWorkspace(new FakeExplorerBackend());
        var tree = workspace.FolderTreeController;
        const string child = @"\\server\share\Work";
        await tree.ReadAsync((_, _) => Task.FromResult<TreeNode[]>([Node(child)]), @"\\server\share", true, () => { });
        workspace.ToggleTreeExpanded(child);
        await tree.ReadAsync((_, _) => Task.FromResult<TreeNode[]>([]), child, false, () => { });
        Assert.False(tree.Rows[^1].HasChildren);
        Assert.False(tree.IsExpanded(child));
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheVisibleRowsAndReportsTheProblem()
    {
        var tree = new FolderTreeController();
        await tree.ReadAsync((_, _) => Task.FromResult<TreeNode[]>([Node(@"C:\Work")]), @"C:\", true, () => { });
        await tree.ReadAsync((_, _) => throw new IOException("offline"), @"C:\", true, () => { });
        Assert.Equal(2, tree.Rows.Count);
        Assert.Contains("offline", tree.Message);
        tree.Reset();
        Assert.Empty(tree.Rows);
        Assert.Null(tree.Message);
        Assert.Null(tree.Root);
    }

    [Fact]
    public void FolderTree_FlattensExpandedChildren()
    {
        var roots = new[]
        {
            new TreeNode
            {
                Name = "Users",
                Path = @"C:\Users",
                HasChildren = true,
                Children = [new TreeNode { Name = "test", Path = @"C:\Users\test" }],
            },
        };
        var flat = FolderTree.Flatten(roots, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Users" });
        Assert.Equal(2, flat.Count);
        Assert.Equal(1, flat[1].Depth);
    }
}
