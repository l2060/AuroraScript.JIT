# Visual Studio 插件缺陷记录

## 5.0.16 验证结果

以下对照使用 5.0.15 的原始输入。通过新 VSIX 中的语言服务器和本地分类器复测，未启动 VS 界面。后文保留 5.0.15 的复现步骤，便于回归检查。

| 范围 | 本次结果 |
|---|---|
| VS-01、09 至 11 | 87 个输入中，编译失败的 50 个均有错误诊断。其余 37 个中，34 个无错误，3 个对只读成员的写入在执行时失败，编辑器提前报错。两种位置的 `Nulber` 均报 AS3000，修正拼写后参数数量不匹配报 AS4000。 |
| VS-02 至 07 | 原有 42 个会产生编辑且能运行的单文件案例中，38 个改名后结果保持一致，4 个会改变绑定的请求被拒绝。补测捕获变量、类型和字段的改名，检查跨文件同名形参保持不变。 |
| VS-08 | 50 个格式化输入中，原本可编译的 47 个均能继续编译。另测 7 种数值成员访问。 |
| VS-12 至 15 | 已复测逗号和未闭合调用、注释与表达式上下文、相邻运算符及同名局部变量。通过扩展 DLL 验证分类，最终配色由 VS 客户端决定。 |
| VS-16 | 64 个无相互依赖的打开文档中，单次修改的通知由 64 条降至 1 条。依次打开再修改两次的累计通知由 2208 条降至 66 条。全局声明与磁盘变化仍触发相关刷新。 |
| VS-17 | 已核对结构体字段、构造键、读写位置、数组和对象解构、别名、剩余绑定及模块级变量的定义与引用。在当前文档高亮同一绑定，跨模块定义仍指向原文件。 |

新增回归覆盖见 [语言服务测试](../../tests/AuroraScript.LanguageServices.Tests/EditorRegressionTests.cs) 与 [协议测试](../../tests/AuroraScript.LanguageServer.Tests/AuroraLanguageServerTests.cs)。编辑器对本地可确定的契约做静态检查，跨模块链接、动态行为和宿主提供的契约仍以实际编译与运行为准。普通对象字面量的成员可沿直接访问查找，不追踪任意运行时别名，不对缺少静态契约的字段生成重命名编辑。

## VS-17　解构绑定与结构体字段的标记和跳转

```as
type Entry { Number value; }
func read(Entry e) {
    var {value: item} = e;
    var [first, second] = [item, e.value];
    return first + second;
}
```

在 `e.value` 或 `value: item` 的键上跳转，目标是 `Entry.value`。读取 `item`、`first` 或 `second` 时，目标是对应的解构声明。切换光标，当前文档只标记同一绑定。打开缺失的导入模块后，应能直接跳转，无需重新编辑引用文件。

## 5.0.15 复现记录

## VS-01　未知类型与函数签名不兼容没有诊断

复现环境为 AuroraScript for Visual Studio 5.0.15，编译对照为 AuroraScript.Mcp 5.0.10。

```as
@module(TEST);
type Transform(Number value, Nulber b) Number;
native func doubleValue(Number value) Number { return value * 2; }
const Transform transform = doubleValue;
```

1. 编译器在链接时拒绝未知类型 `Nulber`，错误码为 `AS3000`。把错误参数移到 `doubleValue` 的参数列表，仍应报错。
2. 将 `Nulber` 改为 `Number` 后，编译器报 `AS4000`，因为声明需要两个参数，实际函数只有一个。反向不匹配以及同一位置的 `String` 与 `Number` 不匹配也会失败。
3. 以上输入在 VS 语言服务器均未返回错误。双方均用单个 `Number value` 时应当通过。

语言服务的 `AuroraSemanticAnalyzer.DiagnosticWalker` 没有遍历模块的 `FunctionTypes`，处理函数时忽略参数类型，处理变量时只访问初始化表达式。编译器分别由 `LinkedTypeReferenceValidator` 和 `CallableContractAnalyzer` 执行这两类检查。

## 核验范围

2026-12-25，仓库版本 `e4c4521`。直接启动正式 VS 实例中安装的语言服务器，使用客户端相同的 `--visual-studio` 参数。通过 LSP 打开、修改和关闭临时文档，读取诊断和编辑。将返回的编辑按源文件坐标逆序应用到副本，再用本机 MCP 编译或运行。以下代码片段默认放在 `@module(TEST);` 的 `export func run()` 中。光标用 `│` 表示，不属于脚本。

VS-01 至 VS-15 是已复现的行为。VS-16 记录工作量风险。未在 VS 界面操作，因此无法确认客户端是否过滤某条提示、最终叠加颜色或重命名预览的显示方式。未验证断点、监视窗口、安装升级和其他 VS 版本。

| 对照 | 结果 |
|---|---|
| 现有 Release 自动化测试 | 语言服务 317 项、语言服务器 63 项全部通过 |
| 编译器与 VS 的 87 个模块 | 50 个编译失败，VS 对其中 13 个报错，37 个没有错误。37 个编译成功，35 个双方均通过，2 个 VS 只读提示经运行证实正确 |
| 仓库示例，已包含在上行 | 24 个有效文档示例及 `examples/tests/syntax.as` 均通过。7 个无效模块中 VS 仅检出模式变量未赋值。排除专用于代码块模式的 `module-syntax-in-block.as` |
| 重复性 | 两次诊断逐项一致。42 个原脚本可运行且返回修改的单文件重命名用例，从首个编辑位置再次请求均得到相同改写 |
| 格式化 | 首批 50 个输入中原先可编译的 47 个有 1 个被改坏，另用 7 个数值形式确认边界 |
| 正常对照 | 普通局部变量、显式解构别名、数组交换的重命名正确。普通导入跳转能跟随未保存的编辑，关闭后恢复到磁盘位置。3 个独立 TDoc 样例没有误报，2 个内嵌 TDoc 首选修复应用后编译通过 |

这是有意选择的边界样例，包含同一原因的多种变体，不能据此推算实际项目的漏报率。VS-01 用仓库原始 `typed-jobs.as` 的内存副本复测，在签名中追加错误参数时报第 3 行第 29 列，移入实现时报第 10 行第 38 列。修正拼写后报第 28 行第 33 列的赋值错误，三次 VS 均未报错。

## 优先处理可能改坏代码的编辑

以下重命名默认将 `item` 改为 `updated`。修复前如果不能确定编辑范围或目标绑定，应拒绝整次操作并说明原因。不能只修改已知的部分位置。

### VS-02　模板插值引用的范围错误，可能改写文件头

```as
@module(TEST);
export func run() { var item=3;return `a ${item+1}`; }
```

- 表达式插值返回首行第 1 至 4 个字符的替换，文件头从 `@module(TEST);` 变成 `updatedule(TEST);`，实际插值仍为 `item+1`。换成 `${1+item}` 后误改位置随子表达式内的偏移移动。
- 简单插值如 `` `ab ${item}` `` 的引用覆盖整个模板，改完只剩 `return updated;`，结果从字符串 `ab 3` 变成数值 `3`。含两个插值的模板也能复现。
- [AuroraParser.cs](../../src/Compiler/Analyzer/AuroraParser.cs#L1032) 为简单变量传入整个模板范围，复杂表达式用独立词法器解析，位置没有映射回原文件。[AuroraLocalSymbolIndex.cs](../../language-tools/AuroraScript.LanguageServices/Internal/SymbolIndex/AuroraLocalSymbolIndex.cs#L135) 直接采用该范围。应同时验证插值内跳转、引用和重命名，编辑前核对原文及范围。

### VS-03　对象简写的重命名改变字段名

| 原始语句 | 实测结果 | 应生成的写法 |
|---|---|---|
| `var {item}={item:3}; return item;` | `3` 变为 `null` | `var {item:updated}={item:3}; return updated;` |
| `var item=1; {item}={item:3}; return item;` | `3` 变为 `null` | 解构目标改为 `{item:updated}` |
| `var item=3; var map={item}; return map.item;` | `3` 变为 `null` | 构造对象时写为 `{item:updated}` |

[AuroraRenameResolver.cs](../../language-tools/AuroraScript.LanguageServices/Internal/SymbolIndex/AuroraRenameResolver.cs#L44) 对所有引用统一替换为新名称，没有区分同一处标识符同时承担的键名和局部变量两种角色。已有显式别名时不受影响。

### VS-04　重命名未检查同名冲突和变量遮蔽

- `var item=3; var updated=8; return item;` 改后出现重复声明，编译报 `AS2201`。
- `var item=3; {var updated=8; return item;}` 改后编译成功，返回值从 3 变为 8。
- `var item=3; var f=(updated)=>item; return f(8);` 改后闭包读取形参，结果同样从 3 变为 8。

[AuroraRenameResolver.Rename](../../language-tools/AuroraScript.LanguageServices/Internal/SymbolIndex/AuroraRenameResolver.cs#L12) 验证新名称的合法性后直接生成编辑。需要在声明及所有使用点检查改名后仍指向同一符号，包括嵌套函数和内部块。

### VS-05　catch 变量只能改使用点

`try { throw new Error("abc"); } catch(item) { return item.message; }`

从声明发起重命名找不到符号，从使用点发起只改为 `updated.message`，声明仍是 `catch(item)`。执行由返回 `abc` 变成访问未定义值时报错。使用点的跳转也为空。[CollectCatchDeclarations](../../language-tools/AuroraScript.LanguageServices/Internal/SymbolIndex/AuroraLocalSymbolIndex.cs#L354) 注册变量时传入空声明范围。应保存实际标识符范围，缺失时拒绝部分编辑。

### VS-06　形参遮蔽导入别名时，跨文件重命名会误改调用方

```as
// lib.as
@module(LIB);
export func square(n) { return n*n; }
```

```as
// client.as
@module(TEST);
import lib from './lib';
func f(lib) { return lib.square(3); }
export func run() { return f({square:(x)=>x+4}); }
```

运行返回 7，证明调用的是实参对象的方法。编辑器却跳转到模块导出的 `square`，引用列表也包含这个调用。重命名模块导出为 `changed` 后，调用被误改为 `lib.changed(3)`，实际运行报 `cannot be called of null.`。[VisitProperty](../../language-tools/AuroraScript.LanguageServices/Internal/SymbolIndex/AuroraReferenceResolver.cs#L480) 按接收者名称查导入别名，缺少与相邻 `VisitName` 相同的局部绑定排除。跳转、补全和引用需要统一判断接收者身份。

### VS-07　类型重命名遗漏注解和构造位置

`type item { Number x; }` 配合 `var item p=new item {x:3}; return p.x;`，重命名仅改变类型声明。函数类型 `type item(Number n) Number;` 配合 `const item a=f;` 同样漏改，改后编译报 `AS3000`。跨文件 `lib.Num` 可跳转，却不在类型引用列表中。[引用遍历](../../language-tools/AuroraScript.LanguageServices/Internal/SymbolIndex/AuroraReferenceResolver.cs#L307) 处理函数体和初始化值，遗漏了类型引用。需要覆盖参数、返回值、字段、局部注解、构造目标和导入的限定类型。

### VS-08　格式化删除十进制整数字面量与成员点之间的必要空格

`return 1 .toString();` 格式化后变成 `return 1.toString();`，编译报 `AS1000`。再次格式化又变成 `return 1. toString();`。同样影响 `11` 和 `-1`，对照 `1.0`、`1L`、`0x10`、`(1)` 均通过。[ShouldNormalizeSpacing](../../language-tools/AuroraScript.LanguageServices/Features/Formatting/AuroraDocumentFormatter.cs#L493) 无条件去掉点两侧间隔，导致点成为数字的一部分。回归要求是格式化前后词法边界不变、可编译且再次格式化无差异。

## 诊断一致性

### VS-09　编译器拒绝的声明、写入与类型错误没有同步给编辑器

以下按编译器首个错误码统计。此表包含 VS-01 的用例，重复场景用于验证不同声明和使用位置。

| 编译错误 | 漏报样例数 | 触发条件 |
|---|---:|---|
| `AS3000` | 8 | 未知的参数、返回值、字段、类型方法参数、局部变量或构造类型 |
| `AS4000` | 4 | 函数赋值参数数量或类型不符、强类型回调调用参数数量不符 |
| `AS2202` | 8 | `const` 直接赋值、自增、复合赋值、`??=`、解构赋值或改写 `for (const x in ...)` 中的常量 |
| `AS2201` | 5 | 重复函数、同域重复变量及在子块遮蔽外层常量 |
| `AS2108` | 4 | 数值契约收到字符串，包括变量初始化、返回值、结构字段和原生函数实参 |
| `AS2106` | 2 | `var Number x;` 缺少初始化值 |
| `AS2101`、`AS2102` | 3 | 普通对象代替脚本类型实例，或构造时缺少必填字段 |
| `AS2000` | 3 | `void` 返回值、重复的 `case` 或将局部变量作为标签 |

例如单独输入 `const a=1; a++;` 或 `switch(1){case 1:return 2;case 1:return 3;}` 均能复现。[AuroraParseService](../../language-tools/AuroraScript.LanguageServices/Parsing/AuroraParseService.cs#L61) 解析并检查导入，[AuroraSemanticAnalyzer](../../language-tools/AuroraScript.LanguageServices/Semantics/AuroraSemanticAnalyzer.cs#L46) 使用独立遍历器，未运行完整编译的绑定与契约检查。语法错误、缺失导入和部分模式变量诊断仍有效。

### VS-10　局部名称遮蔽内置对象时误报只读

```as
func call(Math) { Math.PI=9; return Math.PI; }
return call({PI:2});
```

执行返回 9，VS 报 `AURORA-BUILTIN-READONLY`。换成解构别名、循环常量、lambda 形参、catch 变量均可复现。普通 `var Math={PI:2};` 对照正常。[诊断作用域登记](../../language-tools/AuroraScript.LanguageServices/Semantics/AuroraSemanticAnalyzer.cs#L506) 没有登记上述全部绑定，[只读检查](../../language-tools/AuroraScript.LanguageServices/Semantics/AuroraSemanticAnalyzer.cs#L470) 随后按名称匹配到内置 `Math`。

### VS-11　相同的只读写入在 switch 和三元表达式中漏报

`Math.PI=9;` 和 `if(true){Math.PI=9;}` 会提示只读。`switch(1){case 1:Math.PI=9;}` 和 `var x=true?(Math.PI=9):0;` 不会。四者均能编译，执行时均被运行时拒绝。因此不能简单把所有“编译通过而编辑器报错”的项目判为误报。[DiagnosticWalker.Visit](../../language-tools/AuroraScript.LanguageServices/Semantics/AuroraSemanticAnalyzer.cs#L105) 的手写分派缺少这两种节点。

## 编辑体验

### VS-12　输入逗号后的活动参数错误，未闭合调用没有提示

在 `func sum(a,b){return a+b;}` 的调用位置请求签名帮助。`sum(1,│2)` 返回索引 1，`sum(1,│ 2)`、`sum(1,│)`、逗号后换行或有注释时仍返回索引 0。未闭合的 `sum(1,│` 返回空。[GetActiveParameter](../../language-tools/AuroraScript.LanguageServices/Internal/BuiltinQuery.cs#L366) 依赖已有实参的范围，没有将逗号后的空槽计入。[签名查询](../../language-tools/AuroraScript.LanguageServices/AuroraLanguageService.cs#L514) 在解析失败时直接返回空。字符串、数组和嵌套调用内部逗号的正常对照需要保留。

### VS-13　补全未正确识别注释、表达式和未完成的局部上下文

- `// note; sw│`、`"note; sw│"`、`{key: │Math.PI}` 和三元表达式冒号后，语言服务器均返回 `switch`、`do` 等语句项。
- `func switch(x) { ca│` 会建议 `case`。反过来，`switch(1) { /* { */ ca│` 中注释内的花括号使正常的 `case` 候选消失。
- 在 `var item=1; var n=│` 手动补全时，候选里没有已声明的 `item`。完整语句位置可以找到。

[StatementKeywords](../../language-tools/AuroraScript.LanguageServices/Internal/AnnotationDocumentation.cs#L125) 检查原始字符，无法区分冒号和括号所处的语法环境。[解析失败时的补全](../../language-tools/AuroraScript.LanguageServices/AuroraLanguageService.cs#L459) 主要依赖成员和全局候选。上述均为协议返回值，客户端可能额外过滤。

### VS-14　悬停提示把相邻运算符合并，或把变量当作关键字

`a?!b:true` 的问号、`a===!b` 和 `a??!b` 的首个运算符位置返回变量 `a` 的说明。写作 `a? !b:true` 后问号说明恢复。在 `var case=1; switch(3){case 3:return case+1;}` 中，最后的变量 `case` 跳转正确，悬停却显示分支文档。[TryGetHover](../../language-tools/AuroraScript.LanguageServices/Internal/AnnotationDocumentation.cs#L17) 将连续运算符字符合并，并按相邻文本猜测上下文关键字。应优先采用真实词法边界和已解析的符号。

### VS-15　VS 本地着色与语言服务器对同一变量分类不一致

直接调用安装版扩展 DLL 中的 `CollectSymbolIndex` 与 `GetIdentifierClassification`。`var Math=3; return Math;` 执行返回 3，语言服务器将两处均标为变量，本地分类器把返回处标为 `AuroraScript.Type`。在 `var x=1,Math=3;` 中，第二个声明本身也被标为类型。[本地分类器](../../language-tools/AuroraScript.VisualStudio/Language/AuroraSyntaxClassification.cs#L1545) 匹配内置类型前未排除同名局部变量。[变量收集](../../language-tools/AuroraScript.VisualStudio/Language/AuroraSyntaxClassification.cs#L1211) 读取第一个声明后直接返回。尚未确认 VS 最终采用哪一层颜色。

## VS-16　每次编辑重新诊断所有打开文档

在互无导入的独立模块中，修改第一份文件使其出现语法错误，再改回正确内容。每次修改都收到与打开文档数相同的诊断通知。错误确实被清除，额外工作量来自未修改的文件。

| 打开数 | 每次改动的通知数 | 依次打开再修改两次的累计通知数 |
|---:|---:|---:|
| 1 | 1 | 3 |
| 8 | 8 | 52 |
| 32 | 32 | 592 |
| 64 | 64 | 2208 |

[PublishWorkspaceDiagnostics](../../language-tools/AuroraScript.LanguageServer/AuroraLanguageServer.cs#L363) 对所有打开的文档调用 `GetDiagnostics`。依次打开 N 个文件时的通知总数为 N(N+1)/2。已测的是请求与通知数量，不能据此断言界面卡顿或具体耗时。若优化，需同时覆盖导入依赖、全局声明、未保存变更和关闭文档时的诊断刷新。

## 审查时的建议处理顺序

1. 优先阻止 VS-02 至 VS-08 的错误写入。验收时实际应用编辑并编译、运行，比较返回值和字段名，检查跨文件的非目标文本完全不变。
2. 统一作用域与契约检查。先补齐语言服务缺失的节点和绑定，再评估如何复用编译器的静态规则。保留不完整输入和宿主类型的处理，避免每次输入都启动完整编译或 JIT。
3. 补齐输入过程中各光标位置的签名、补全与悬停测试。VS 本地分类器重点覆盖内置名称被遮蔽的情况。
4. 独立测量多文件编辑的延迟、分配和通知数，再决定增量诊断方案。
