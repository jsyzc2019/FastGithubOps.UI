using FastGithub.Configuration;
using FastGithub.DomainResolve;
using FastGithub.Diagnostics;
using FastGithub.Http;
using Microsoft.AspNetCore.Builder;
using System;
using System.IO;
using System.Linq;

namespace FastGithub
{

    class Program
    {
        /// <summary>
        /// 程序入口
        /// </summary>
        /// <param name="args"></param>
        public static void Main(string[] args)
        {
            ConsoleUtil.DisableQuickEdit();
            var contentRoot = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrEmpty(contentRoot) == false)
            {
                Environment.CurrentDirectory = contentRoot;
            }

            // 【v2.6.6】自检模式：跑完纯内存断言后立刻退出，不启动任何服务。
            // 存在的意义是让"熔断计数/退避"这类**只在故障期才暴露**的问题
            // 能在不发故障、不等 98 分钟的前提下被确定性验证。
            // 注意：过去 IpAddressFilterSelfTest 写好了却没有调用点，等于从未真正执行过。
            if (RunSelfTest(args))
            {
                Environment.Exit(0);
            }

            // UI进程会显式传入它将要访问的端口。必须在 ConfigureWebHost 之前完成，
            // 否则 GlobalListener.UiHttpPort 已按默认逻辑选好端口，两端会对不上。
            ApplyUiHttpPort(args);

            var options = new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = contentRoot
            };
            CreateWebApplication(options).Run(singleton: true);
        }

        /// <summary>
        /// 应用UI内部通信端口。
        /// 仅当传入的是合法端口且当前可用时才采用；否则回退到动态分配，
        /// 保证主程序不会因为一个坏参数而起不来。
        /// </summary>
        /// <param name="args"></param>
        private static void ApplyUiHttpPort(string[] args)
        {
            var value = GetArgumentValue(args, "--UiHttpPort");
            if (int.TryParse(value, out var port) == false || port <= 0 || port > 65535)
            {
                return;
            }

            // 端口被占用时不能抢占：UDP日志端口与UI通信端口都复用了同一个基数，
            // 但两者一个是TCP一个是UDP，互不冲突，这里只校验TCP。
            if (GlobalListener.CanListenTcp(port) == false)
            {
                return;
            }

            GlobalListener.SetUiHttpPort(port);
        }

        /// <summary>
        /// 若传入了 <c>--SelfTest</c>，则执行全部自检并返回 true（表示应以自检结果退出）
        /// </summary>
        private static bool RunSelfTest(string[] args)
        {
            if (args.Any(item => string.Equals(item, "--SelfTest", StringComparison.OrdinalIgnoreCase)) == false)
            {
                return false;
            }

            Console.WriteLine("=== FastGithub 自检 ===");
            var failed = IpAddressFilterSelfTest.Run();
            failed += DohBackoffSelfTest.Run();

            // 【v2.6.9】必须有调用点：过去IpAddressFilterSelfTest 写好了却从未被调用，
            // 等于从未真正执行过。新增自检若不同步注册，同样会重蹈覆辙。
            failed += IpHealthTrackerSelfTest.Run();

            // 【v2.6.11】hosts 源 JSON/文本双格式解析自检
            failed += HostsSourceSelfTest.Run();

            // 【v2.6.12】meta 官方段解析/归属/采样自检
            failed += MetaRangeSelfTest.Run();

            // 【v2.6.13】候选池策略（合并/成功IP/测速周期）与 TLS 证书策略自检
            failed += CandidatePolicySelfTest.Run();
            failed += HttpCandidateSelfTest.Run();
            failed += GitHubIpConfigSelfTest.Run();
            failed += TlsPolicySelfTest.Run();

            // 【v2.6.14】候选IP 持久化（往返/旧格式/坏文件）、DoH 失败去抖、遥测超时策略
            failed += PersistenceSelfTest.Run();
            failed += DohEndpointSelfTest.Run();
            failed += TelemetryPolicySelfTest.Run();

            // 透明拦截运行态聚合与冲突恢复幂等门控自检
            failed += PacketInterceptStateSelfTest.Run();

            Console.WriteLine(failed == 0
                ? "=== 自检全部通过 ==="
                : $"=== 自检失败 {failed} 项 ===");

            if (failed > 0)
            {
                Environment.ExitCode = 1;
            }

            return true;
        }

        /// <summary>
        /// 读取 <c>--Key=Value</c> 或 <c>--Key Value</c> 两种形式的参数值
        /// </summary>
        /// <param name="args"></param>
        /// <param name="key"></param>
        /// <returns></returns>
        private static string? GetArgumentValue(string[] args, string key)
        {
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg.StartsWith($"{key}=", StringComparison.OrdinalIgnoreCase))
                {
                    return arg[(key.Length + 1)..];
                }

                if (string.Equals(arg, key, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    return args[i + 1];
                }
            }

            return null;
        }

        /// <summary>
        /// 创建host
        /// </summary>
        /// <param name="options"></param>
        /// <returns></returns>
        private static WebApplication CreateWebApplication(WebApplicationOptions options)
        {
            var builder = WebApplication.CreateBuilder(options);
            builder.ConfigureHost();
            builder.ConfigureWebHost();
            builder.ConfigureConfiguration();
            builder.ConfigureServices();

            var app = builder.Build();
            app.ConfigureApp();
            return app;
        }

    }
}
