# AuroraScript switch 语句设计提案

本文供编译器实现评审使用，描述拟议语法。首版提供常量分派语句，适用于动态消息、字符串命令、状态码和枚举。保持 [语言设计原则](../docs/language-design.md) 中的动态值、显式契约和热更新边界。

## 写法

```as
enum Mode { Read, Write, Append }

func access(mode) String {
    switch (mode) {
        case Mode.Read:
            return "r";
        case Mode.Write, Mode.Append:
            return "w";
        default:
            return "?";
    }
}

func classify(value) String {
    switch (value) {
        case null:  return "missing";
        case false: return "disabled";
        case 0:     return "zero";
        case "0":   return "text";
        default:    return "other";
    }
}
```

```ebnf
switchStatement = "switch" "(" expression ")" "{" caseArm { caseArm } [ defaultArm ] "}" ;
caseArm         = "case" constant { "," constant } ":" body ;
defaultArm      = "default" ":" body ;
body            = statement { statement } ;
```

- 只在语句位置识别 `switch (…) {`。用词法单元匹配括号，保留 `switch(x);` 这样的既有函数调用。仅在分支边界识别 `case` 和 `default`，允许 `obj.case`、`var default = 1;` 等既有标识符用法。分支内遇到同名调用或赋值时，不能只凭单词截断分支。
- 至少一个 `case`。`default` 可省略，至多一个且放最后。连续空标签报错并提示使用逗号合并，显式空操作写 `case 0: {}`。分支内可直接写多条语句。
- 选择表达式求值一次，保留原始值和类型。命中后仅执行对应分支，末尾自动退出。未命中且没有 `default` 时执行后续语句。表达式抛错时按现有异常语义传播。
- 每个分支拥有独立块作用域，允许不同分支复用局部名，继续遵守外层 `const` 不可遮蔽的规则。标签在进入分支作用域之前解析。
- `break;` 可提前退出最近的循环或 switch。`continue;` 始终指向最近的循环，无外层循环时报错。两者均不得跨越函数或 Lambda 边界。首版没有贯穿、`goto case` 或 switch 表达式。

## 匹配与常量

**按脚本值的类别匹配，数字内部按精确数值比较。** 选择值可以是任意动态值。标签限于可在编译期确定的 null、布尔、数字和字符串。对象、数组、函数等选择值走未命中路径，不触发转换、取属性或用户定义的相等比较。

| 类别 | 匹配规则 | 示例 |
|---|---|---|
| null | 只匹配 null | 不匹配 0 或 false |
| Boolean | 仅同值布尔 | true 不匹配 1 |
| String | 顺序比较，区分大小写 | "1" 不匹配 1，"GET" 不匹配 "get" |
| 数字和枚举 | 复用精确数字比较，禁止统一转 double | 1、1L、1UL、1.0 及值为 1 的枚举是同一个标签 |

[ValueOps.EqualBoolean](../../src/Runtime/ValueOps.cs) 会尝试跨类别数值转换。直接把 switch 展开成普通 `==` 链会让 `classify("0")` 命中 `false`。需要宽松比较时仍可显式写 `if`。运行期先判类别，只有双方均为数字时才复用数值相等逻辑，包括 `TryCompareInteger64`。禁止按 CLR 装箱类型或优化后的内部存储标签定义语言行为。

- 首版标签允许字面量、带符号数值、已证明可折叠的模块级 `const` 和枚举成员，包括可静态解析的稳定导入。拒绝调用、运行时属性、可变变量和无法证明的常量。暂不引入局部常量求值器。先绑定名称以排除局部遮蔽，再复用 [ModuleConstInliningAnalyzer](../../src/Compiler/Backend/Analysis/ModuleConstInliningAnalyzer.cs)。不可直接按同名模块符号取值。
- 在编译期按同一匹配规则查重，包括同一分支内的重复。错误指向后一个标签，并指出首次出现的位置。数值键可规范为符号和无符号幅值，非整数或超出整数域的浮点数保留浮点语义。正负零合并。拒绝非有限数值标签，运行期非有限值走未命中路径。
- `case 1.5` 合法。动态值 1.5 不能经截断命中 1。大整数必须保留后缀体现的精度，`9007199254740993L` 与 `9007199254740992L` 是不同标签。枚举沿用现有整数语义，不推断穷尽性。

## 编译器落地

1. **语法树与遍历。** 在 [AuroraParser](../../src/Compiler/Analyzer/AuroraParser.cs) 增加语句分派与分支解析。新增 `SwitchStatement`，包含选择表达式、有序分支和可选默认块。分支保留标签表达式、源码范围和一个 `BlockStatement`。维护父节点、源码位置、`IAstVisitor`、`AstTraversal`、函数报告和调试序列点。分支中的嵌套函数按现有块规则收集。
2. **绑定与数据流。** 在 `FunctionBinder` 复用块作用域。在 [TypedFunctionBuilder](../../src/Compiler/Backend/Code/TypedFunctionBuilder.cs) 对选择表达式分析一次，从求值后的状态分别进入各分支。把正常结束和跳至本 switch 的 break 合并到出口，无 default 时加入未命中路径。返回、抛出、跳至外层循环的 continue 不参与正常合并。同步检查局部定义、整数范围、对象形状、闭包捕获和返回类型推导。不能仅凭 `Fallthrough.Never` 丢掉 break 路径。
3. **跳转与异常。** 解析时分开判断可 break 和可 continue 的目标。绑定阶段分别跟踪最近目标及其 finally 深度。发射时 switch 只压入 `_breakLabels`。复用 [TypedCilEmitter](../../src/Compiler/Backend/Emission/TypedCilEmitter.cs) 的 `br`、`leave` 和 finally 控制转移机制。现有 `LoopsWithFinallyTransfer` 仅标记循环，需扩展目标分析。只有存在跨 finally 的 break 时才为对应 switch 生成处理逻辑，捕获 break、原样重抛 continue，不拦截 return 或普通异常。普通 switch 不引入异常处理区。
4. **生成 CIL。** 推荐独立的 `TypedCilEmitter.Switch.cs`。将选择值保存到一个类型合适的 IL 局部，所有标签共享分支入口和结束标签。先实现顺序比较作为语义基准，再按下表优化。只在含 switch 的函数中生成分派计划，避免给无关函数增加集合或扫描。

| 输入 | 首选策略 | 保护条件 |
|---|---|---|
| 少量常量 | 直接比较并跳转 | 原生值直接比较，动态值先判断类别 |
| 密集整数或枚举 | 减去最小值，使用 `OpCodes.Switch` | 用足够宽的算术检查跨度、偏移和范围，空槽与越界均走未命中路径 |
| 稀疏整数、64 位整数 | 有序比较树 | 保留符号和精度，避免按最大键分配跳表 |
| 字符串 | 少量直接比较，较多时按长度分组再逐字比较 | 先排除 null，同长度仍须验证完整文本 |
| 混合动态值 | 按类别分流，再使用对应策略 | 数字转索引前验证整数性和范围，失败时仍需检查其他可匹配的数字标签 |

所有分派数据在编译期生成。普通命中和未命中路径不得为分派创建字典、数组、闭包或装箱对象。跳表和比较树的切换阈值由测量决定。初版先保证语义正确，避免引入全局缓存、运行期哈希注册和新的公共 API。

## 验收

| 测试 | 预期 |
|---|---|
| `switch (next())`，首项、末项、未命中和异常 | 调用次数均为 1，异常不执行默认分支 |
| `classify(null/false/0/"0")` 分别调用 | 依次返回 missing、disabled、zero、text |
| `case 1, 1L:`、同值枚举别名、正负零 | 编译时报重复，报告两处源码位置 |
| 分数、负数、整数极值、跳表空槽、超出 2⁵³ 的相邻整数 | 与逐项精确比较结果一致 |
| 同名分支局部、闭包捕获、变量遮蔽模块常量 | 没有跨分支泄漏或错误的常量内联 |
| 循环内 switch、switch 内循环、嵌套 finally | break 命中最近可退出目标，continue 命中循环，清理逻辑执行一次 |
| 无 default、分支提前 break、所有分支 return | 出口状态和返回契约正确 |
| 模块、普通函数、native 函数、Lambda、CompileBlock、热更新 | 保持相同语义，替换时重建受影响的分派计划 |

按框架支持范围覆盖 Dynamic、OnlyRun 和 Persistence。运行 `dotnet test tests/AuroraScript.Tests -c Release`。用等价的单次求值、严格类别比较作为基线，覆盖 2、4、8、16、64 个标签，分别测首项、末项、均匀命中和未命中。对比结果、编译时间、首次及稳态执行、端到端时间、分配量、峰值内存和生成 IL 大小，并用不含 switch 的脚本检查回归。

后续可单独评审 `case is Number n when n > 0:`。类型分支会重叠，必须按源码顺序检查，绑定只在成功路径可见，守卫失败继续匹配。不得把常量分派跨过类型分支或有副作用的守卫。正式交付语言功能时再同步语言服务、诊断、语法高亮及公开文档。
