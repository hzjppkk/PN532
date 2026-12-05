using PN532.Contracts;

namespace PN532.Presentation;

/// <summary>Status texts shared by all shells so they report module state identically.</summary>
public static class HostText
{
    public static string ModuleSummary(IAppHost host, string? startupProblem)
    {
        var modules = string.Join("    ", host.Modules.Select(s =>
            $"{s.Descriptor.DisplayName}：{StatusText(s.Status)}{(s.Detail is null ? "" : $"（{s.Detail}）")}"));
        return startupProblem is null ? modules : $"{startupProblem}    {modules}";
    }

    public static string StatusText(ModuleStatus status) => status switch
    {
        ModuleStatus.Loaded => "已加载",
        ModuleStatus.Disabled => "已禁用",
        ModuleStatus.DependencyUnavailable => "依赖不可用",
        _ => "加载失败",
    };
}
