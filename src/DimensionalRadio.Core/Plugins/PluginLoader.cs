using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Core.Plugins;

/// <summary>本地有、但拒绝加载的文件。要显示给用户看，不能悄悄跳过。</summary>
public sealed record RejectedPlugin(string FileName, string Reason);

/// <summary>加载结果：成功加载的插件，和被拒绝的文件。</summary>
public sealed record PluginLoadResult(IReadOnlyList<IRadioPlugin> Loaded, IReadOnlyList<RejectedPlugin> Rejected);

/// <summary>
/// 从目录里加载插件 DLL。
///
/// 两条规矩：
/// 1. **只加载登记过的文件**。本地 plugins 目录里放一个来路不明的 DLL 不会被执行 ——
///    文件名和 MD5 都要能和仓库清单对上，否则直接跳过。
/// 2. **插件坏了不能连累主程序**。加载失败、构造函数抛异常、契约版本对不上，都只记一条日志。
///
/// 契约程序集不从这里加载 —— 它由主程序自己带，插件包里不复制副本，避免一个类型两套定义。
/// </summary>
public static class PluginLoader
{
    public const string ContractAssemblyName = "DimensionalRadio.Plugin.Abstractions";

    /// <summary>宿主当前的契约版本：Abstractions.dll 自己程序集上打的声明。</summary>
    private static readonly int CurrentContract =
        typeof(IRadioPlugin).Assembly.GetCustomAttribute<PluginContractAttribute>()!.Version;

    /// <summary>已经挂过依赖解析的目录，避免反复订阅。</summary>
    private static readonly HashSet<string> Probed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 插件跑在可回收的加载上下文里，这样卸载/更新前能先把它整个卸掉、放开文件句柄。
    /// 默认上下文加载了就卸不掉，删 DLL 会报 Access denied。
    /// </summary>
    private static AssemblyLoadContext? _context;

    private static AssemblyLoadContext Context =>
        _context ??= new AssemblyLoadContext("radio-plugins", isCollectible: true);

    /// <param name="directory">本地插件目录。</param>
    /// <param name="trusted">仓库登记过的「文件名 → MD5」。没在里面的文件一律不加载。</param>
    /// <summary>
    /// 卸掉整个插件上下文，放开所有插件文件的手柄。
    /// 卸载或覆盖插件之前必须先调这个，不然系统还锁着 DLL。
    /// </summary>
    public static void Unload()
    {
        if (_context is null) return;

        _context.Unload();
        _context = null;
        Probed.Clear();

        // 可回收上下文要等 GC 才真正释放文件句柄，收两轮把存活对象和终结队列都排干净。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <param name="exclude">待删清单里的路径，直接跳过。</param>
    /// <param name="skipVerification">开发者模式：true 时不对 MD5、不查登记，目录里的 DLL 都尝试加载。</param>
    public static PluginLoadResult LoadAll(string directory, IReadOnlyDictionary<string, string> trusted,
        IReadOnlySet<string>? exclude = null, bool skipVerification = false)
    {
        if (!Directory.Exists(directory)) return new PluginLoadResult([], []);

        directory = Path.GetFullPath(directory);
        EnsureDependencyProbe(directory);

        var plugins = new List<IRadioPlugin>();
        var rejected = new List<RejectedPlugin>();
        var files = Directory.EnumerateFiles(directory, "*.dll").ToList();

        // 第一遍：处理登记过的插件，同时把它们 deps.json 里声明的依赖收集起来。
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var name = Path.GetFileNameWithoutExtension(file);

            if (string.Equals(name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
            if (exclude is not null && exclude.Contains(Path.GetFullPath(file))) continue;

            // 严格模式下没登记的直接拒；开发者模式放行，加载结果自担。
            if (!skipVerification && !trusted.ContainsKey(fileName)) continue;

            if (!skipVerification)
            {
                var expected = trusted[fileName];
                var actual = Convert.ToHexString(MD5.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

                if (!string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    // 用户看得懂的说法：文件对不上就是下错了或者被换过，重下就行。
                    rejected.Add(new RejectedPlugin(fileName, "核验错误，请重新下载"));
                    RadioLog.Warn($"插件 {fileName} 的 MD5 和仓库登记的对不上（登记 {expected}，实际 {actual}），拒绝加载");
                    continue;
                }
            }
            else
            {
                RadioLog.Warn($"开发者模式：{fileName} 跳过来源校验直接加载");
            }

            try
            {
                // 用字节流加载而不是按路径：旧上下文还钉着时，按路径加载可能解析回
                // 旧映像（实测同进程 Reload 装完新文件仍报旧版本）；流加载永远读当前盘上字节。
                using var stream = File.OpenRead(Path.GetFullPath(file));
                var assembly = Context.LoadFromStream(stream);
                RadioLog.Info($"[插件加载] {fileName} → 程序集 v{assembly.GetName().Version}");
                var pluginTypes = assembly.GetTypes()
                    .Where(type => !type.IsAbstract && !type.IsInterface && typeof(IRadioPlugin).IsAssignableFrom(type))
                    .ToArray();

                // 没有插件实现的 DLL 是插件带进来的依赖：加载进上下文备用就行，不参与契约核验。
                if (pluginTypes.Length == 0) continue;

                // 插件本体：契约版本读程序集声明，实例化之前就比对。对不上的 DLL 连构造函数都不碰 ——
                // 老插件在构造时用旧签名会炸出一堆 Method not found，用户看不懂也没意义。
                var declared = assembly.GetCustomAttribute<PluginContractAttribute>()?.Version;
                if (declared != CurrentContract)
                {
                    var reason = declared is null
                        ? $"缺少契约声明（契约 v{CurrentContract}），请用配套 SDK 重新构建"
                        : $"契约版本 v{declared} 与当前 v{CurrentContract} 不一致，禁止载入";
                    rejected.Add(new RejectedPlugin(fileName, reason));
                    RadioLog.Warn($"插件 {fileName} {reason}");
                    continue;
                }

                foreach (var type in pluginTypes)
                {
                    if (Activator.CreateInstance(type) is not IRadioPlugin plugin) continue;

                    plugins.Add(plugin);
                    RadioLog.Info($"已加载插件：{plugin.Name} v{plugin.Version}（{plugin.Id}，程序集 v{assembly.GetName().Version}）");
                }
            }
            catch (Exception exception)
            {
                rejected.Add(new RejectedPlugin(fileName, $"加载失败，禁止载入：{Describe(exception)}"));
                RadioLog.Warn($"插件加载失败：{file}", exception);
            }
        }

        if (skipVerification) return new PluginLoadResult(plugins, rejected);

        // 剩下的 DLL 一个都放行：插件本体、插件依赖，都要在仓库登记过。
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var name = Path.GetFileNameWithoutExtension(file);

            if (string.Equals(name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
            if (exclude is not null && exclude.Contains(Path.GetFullPath(file))) continue;
            if (trusted.ContainsKey(fileName)) continue;

            rejected.Add(new RejectedPlugin(fileName, "未在仓库登记，禁止载入"));
            RadioLog.Warn($"本地文件 {fileName} 未在仓库登记，禁止载入");
        }

        return new PluginLoadResult(plugins, rejected);
    }

    /// <summary>
    /// 挑一句能给用户看的报错。反射调用的异常外面套着壳（Message 是
    /// "target of an invocation" 这种没人看得懂的），真实原因要往里挖。
    /// </summary>
    private static string Describe(Exception exception) => exception switch
    {
        ReflectionTypeLoadException load => load.LoaderExceptions
            ?.FirstOrDefault(item => item is not null)?.Message ?? load.Message,
        TargetInvocationException { InnerException: not null } invoke => Describe(invoke.InnerException!),
        _ => exception.Message
    };

    /// <summary>
    /// 插件目录里的依赖（不是插件本体的 DLL）按需解析。
    /// 依赖的 MD5 照样在 LoadAll 里按 trust 表核验 —— 这里说的"不校验"是指不核契约：
    /// 第三方库身上没有插件契约声明，加载进上下文供解析用就行。
    /// </summary>
    private static void EnsureDependencyProbe(string directory)
    {
        if (!Probed.Add(directory)) return;

        Context.Resolving += (context, name) =>
        {
            // 契约程序集统一复用主程序默认上下文里那份，兼容同契约下的 SDK 次版本差异。
            if (string.Equals(name.Name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
                return typeof(IRadioPlugin).Assembly;

            var candidate = Path.Combine(directory, name.Name + ".dll");

            if (!File.Exists(candidate)) return null;

            using var stream = File.OpenRead(candidate);
            return context.LoadFromStream(stream);
        };
    }
}
