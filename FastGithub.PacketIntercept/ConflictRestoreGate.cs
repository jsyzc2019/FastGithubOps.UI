using System.Threading;

namespace FastGithub.PacketIntercept
{
    /// <summary>
    /// 冲突解决器（如系统代理 ProxyOverride）的幂等恢复门控。
    /// <para>确保仅在已执行过 Solve 之后才允许执行 Restore，且无论是降级失败时提前回滚，
    /// 还是正常停机时触发 StopAsync，Restore 都至多执行一次。</para>
    /// </summary>
    public sealed class ConflictRestoreGate
    {
        private int solved;
        private int restored;

        /// <summary>
        /// 标记冲突解决器已完成一次 Solve，开放后续一次 Restore 机会。
        /// </summary>
        public void MarkSolved()
        {
            Volatile.Write(ref this.restored, 0);
            Volatile.Write(ref this.solved, 1);
        }

        /// <summary>
        /// 尝试获取唯一一次 Restore 执行权；未 Solve 或已 Restore 时返回 false。
        /// </summary>
        public bool TryAcquireRestore()
        {
            if (Volatile.Read(ref this.solved) == 0)
            {
                return false;
            }

            return Interlocked.Exchange(ref this.restored, 1) == 0;
        }
    }
}
