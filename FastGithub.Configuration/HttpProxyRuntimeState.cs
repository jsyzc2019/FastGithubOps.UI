namespace FastGithub.Configuration
{
    /// <summary>
    /// 正向代理运行时状态。
    /// 放在 Configuration 层是因为 HttpServer（写入方）与 PacketIntercept（读取方）
    /// 都只引用本工程，彼此不引用，无法直接共享类型。
    /// </summary>
    public static class HttpProxyRuntimeState
    {
        /// <summary>
        /// 通过端口预检并加入 Kestrel 监听配置的回环正向代理端口。未注册时为空。
        /// </summary>
        public static int? ListenedPort { get; set; }
    }
}
