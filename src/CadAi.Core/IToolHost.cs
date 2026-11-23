using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 工具宿主。Core 只认这个接口，AutoCAD 那一侧实现它。
    /// 这样对话循环、LLM、UI 全部可以脱离 CAD 单独运行和测试。
    /// </summary>
    public interface IToolHost
    {
        /// <summary>图纸/环境的一句话摘要，注入系统提示词。</summary>
        string ContextBrief();

        /// <summary>
        /// 执行一个工具，返回 JSON 字符串。
        /// 约定：失败也返回 JSON（{"error":"..."}），不要抛异常给模型看堆栈。
        /// </summary>
        string Invoke(string tool, JObject args);
    }
}
