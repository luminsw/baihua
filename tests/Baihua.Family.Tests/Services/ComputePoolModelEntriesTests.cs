using Baihua.Contracts.ComputePool;
using Baihua.Modules.Family.Controllers.ComputePool;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>算力池 /mg/pool/v1/models：远端模型展示名前缀主机名，但路由 id 不能改。</summary>
public class ComputePoolModelEntriesTests
{
    private static ComputePoolNodeDto Node(string name, bool isLocal, params string[] models)
        => new()
        {
            Name = name,
            IsLocal = isLocal,
            HostUrl = isLocal ? "http://192.168.3.19:8788" : "http://192.168.3.9:8788",
            Providers =
            [
                new ComputeProviderDto
                {
                    Models = models.Select(m => new ComputeModelDto { Name = m }).ToList()
                }
            ]
        };

    [Fact]
    public void RemoteModel_GetsHostPrefix_ButRoutingIdIsUnchanged()
    {
        var view = new ComputePoolViewDto
        {
            Nodes =
            [
                Node("杏雨院", true, "Qwen3-8B-4bit", "mlx-community/Qwen3-4B-4bit"),
                Node("望月台", false, "qwen3-4b"),
                Node("桃夭馆", false, "qwen2.5-vl-7b")
            ]
        };

        var entries = ComputeGatewayController.BuildPoolModelEntries(view);

        var remote = Assert.Single(entries, e => e.Id == "qwen3-4b");
        Assert.Equal("望月台 · qwen3-4b", remote.Name);
        Assert.Equal("qwen3-4b", remote.Id);
        Assert.Equal("望月台", remote.SourceHost);
        Assert.Equal("桃夭馆 · qwen2.5-vl-7b", Assert.Single(entries, e => e.Id == "qwen2.5-vl-7b").Name);
        var local = Assert.Single(entries, e => e.Id == "mlx-community/Qwen3-4B-4bit");
        Assert.Equal("mlx-community/Qwen3-4B-4bit", local.Name);
        Assert.Null(local.SourceHost);
    }

    [Fact]
    public void LocalModel_WinsWithoutPrefix_WhenSameIdAlsoOnRemote()
    {
        var view = new ComputePoolViewDto
        {
            Nodes =
            [
                Node("杏雨院", true, "qwen3-4b"),
                Node("望月台", false, "qwen3-4b")
            ]
        };

        var entry = Assert.Single(ComputeGatewayController.BuildPoolModelEntries(view));
        Assert.Equal("qwen3-4b", entry.Id);
        Assert.Equal("qwen3-4b", entry.Name);
        Assert.Null(entry.SourceHost);
    }

    [Fact]
    public void RemoteModel_WithoutDisplayName_FallsBackToHostUrl()
    {
        var remote = Node("", false, "qwen3-4b");
        var view = new ComputePoolViewDto { Nodes = [remote] };

        var entry = Assert.Single(ComputeGatewayController.BuildPoolModelEntries(view));
        Assert.Equal("192.168.3.9 · qwen3-4b", entry.Name);
        Assert.Equal("192.168.3.9", entry.SourceHost);
    }
}
