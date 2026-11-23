using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.PacketIntercept
{
    /// <summary>
    /// tcp拦截器接口
    /// </summary>
    interface ITcpInterceptor
    {
        /// <summary>
        /// 拦截器标识（用于运行态诊断与故障日志）
        /// </summary>
        string Name { get; }

        /// <summary>
        /// 是否需要启用 WinDivert 端口改写（原端口未被占用直接监听时为 false）
        /// </summary>
        bool NeedsIntercept { get; }

        /// <summary>
        /// 拦截数据包
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task InterceptAsync(CancellationToken cancellationToken);
    }
}