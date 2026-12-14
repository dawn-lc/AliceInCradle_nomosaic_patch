using System.Runtime.CompilerServices;

// 发布前回归测试（tests/AIC_nomosaic_tool.Tests）直接引用内部类型做断言，
// 避免像旧版 python 脚本那样用反射字符串调用、改个方法名就静默失效。
// 两边都不签名，无需公钥。
[assembly: InternalsVisibleTo("AIC_nomosaic_tool.Tests")]
