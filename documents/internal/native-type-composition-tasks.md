# NativeType 业务继承与动态属性实施清单

[设计与使用约定](native-type-composition.md)定义注册、传参、成员访问和生命周期。以下按交付结果列出实现位置、测试输入与复测方式。基础引用模型的对照版本为 `e0e612d`。下文单独列出示例类型移除 `ScriptObject` 继承前后的对照。

## 一　普通宿主引用与直调

- [x] **保存基线与测试类型。** 使用改动前的 Release 运行时和生成器。对照[原有 Vec2](../../tests/AuroraScript.Tests/Host/Vec2.cs)和[普通类 PlainVec2](../../tests/AuroraScript.Tests/Host/PlainNativeTypes.cs)。
- [x] **生成和注册。** [生成器](../../language-tools/AuroraScript.Hosting.Generators/AuroraNativeObjectGenerator.cs)按标注识别同轮源码中的普通类，生成注册方法、成员元数据与弱类型适配方法。普通类无需调用 `base(NativePrototype)`。[配置快照](../../src/EngineOptions.cs)与[导出目录](../../src/Compiler/Backend/HostExportCatalog.cs)共同检查三个注册入口。
- [x] **原始引用往返。** [ScriptDatum](../../src/Runtime/ScriptDatum.cs)沿用引用和 64 位载荷。x64 实测 16 B。脚本 Object 接收普通宿主对象，C# ScriptObject 参数保留原限制。
- [x] **身份语义。** 真值、类型名、相等、哈希、HashMap 和装箱后的值比较保留引用身份。两个业务 `Equals` 相等的实例可分别作为键，修改业务哈希涉及的字段后仍能查回原值。
- [x] **直接调用。** [IL 发射器](../../src/Compiler/Backend/Emission/TypedCilEmitter.NativeObjects.cs)为推断明确的字段、构造、访问器和方法使用 CLR 类型。保留空值、写入范围和求值顺序检查。

| 验证场景 | 验收依据 |
|---|---|
| 泛型追加、Type 列表、程序集扫描 | 泛型约束为 `where T : class`，配置阶段拒绝未标注类、只实现接口的类、包和内置值接收者。泛型追加与扫描去重，显式重复列表报错 |
| 缺少有效生成元数据 | 即使手写标记和同名注册方法，仍在引擎构建阶段拒绝 |
| 构造函数与同名 CLR 重载 | 只绑定显式导出的构造函数和匹配脚本名的重载。未导出构造函数的 Actor 可传入，脚本不能 `new Actor()` |
| `PlainVec2(3,4)` 通过脚本方法、数组和闭包 | x 变为 6，y 保持 4，宿主取回同一实例。脚本类型名为 PlainVec2，旧 Vec2 的存储标签保持 Object |
| 持久化程序集中的 `point$native` 和 `strike$native` | 断言 `newobj`、`ldfld`、`stfld`、`callvirt` 的目标。point 只构造一次 PlainVec2，strike 没有构造指令。两者均无装箱、新建数组、Datum 包装、动态属性分派、扩展查找或 ScriptObject 可写性探测 |

测试入口包括 [生成器诊断](../../tests/AuroraScript.Tests/AuroraExportGeneratorDiagnosticTests.cs)、[配置](../../tests/AuroraScript.Tests/EngineOptionsAndSourceTests.cs)、[重载绑定](../../tests/AuroraScript.Tests/NativeExportBindingTests.cs)和[直接调用 IL](../../tests/AuroraScript.Tests/NativeObjectDirectCallTests.cs)。

## 二　业务继承与导出

- [x] **合并成员。** [类型目录](../../src/Compiler/Backend/HostExportCatalog.NativeObjects.cs)先收集各程序集，再自基类向下合并实例导出。真正的 override 保留原名与虚分派，遮蔽和改名给出双方声明。构造函数与静态成员按声明类型处理。
- [x] **限制可见性。** 显式标注的子类与基类须一同注册。未标注的 Elite 使用 Actor 契约。已标注但未选择的 Boss 即使来自其他引擎、宿主返回值、绑定方法或容器，也须在当前引擎检查。避免入口遍历整个对象图。
- [x] **验证调用边界。** 覆盖基类形参、抽象契约、方法取值、强类型回调、数组、闭包、跨模块和 `CompileBlock`。`UserState` 支持已注册的普通宿主引用和脚本对象，覆盖强弱类型上下文、调用覆盖、回调、跨引擎检查和调用帧恢复。

[跨程序集测试](../../tests/AuroraScript.Tests/AuroraExportGeneratorDiagnosticTests.cs)分别生成基类与派生类所在的程序集，逆序选择并比较声明。Dragon 的虚方法将 HP 从 80 减至 76，继承的存储只有一份，未导出的业务字段不可见。

## 三　可选动态属性

- [x] **单引用存储。** [IDynamicExtensible](../../src/Hosting/IDynamicExtensible.cs)只声明能力。生成器为首次启用的 NativeType 添加一个非序列化引用和静态 ref 访问器。普通类、继承同一能力的派生类及旧 ScriptObject 无新增字段。
- [x] **惰性分配。** [NativeDynamicFields](../../src/Runtime/Property/NativeDynamicFields.cs)复用 HiddenClass 与槽位。首次新增分配容器与两槽数组，删除释放旧引用，删除最后一键或调用 `ClearDynamicMembers` 断开容器。
- [x] **统一访问。** [NativeMembers](../../src/Runtime/NativeMembers.cs)和 [ObjectOps](../../src/Runtime/ObjectOps.cs)按实际导出优先处理点号、弱别名、计算键、复合写入与删除。数值索引保留 IAuroraNativeIndexer 语义。可证明目标封闭时，未知点号成员在编译期报告。
- [x] **对象操作。** [枚举](../../src/Runtime/IterationOps.cs)、[对象内置函数](../../src/Runtime/Types/TypeConstruct/ScriptObjectConstructor.cs)和 [JSON](../../src/Runtime/Serialization/ScriptJsonSerializer.cs)复用成员顺序。禁止冻结、使用普通宿主实体作为原型或克隆实体。

[NativeCompositionTests](../../tests/AuroraScript.Tests/NativeCompositionTests.cs)覆盖以下边界。

| 输入 | 验收依据 |
|---|---|
| Actor 实际为 Boss，设置 `a["phase"]` 并执行 `a.phase++` | 修改 Boss.Phase，扩展区没有 phase。弱别名及 Object.assign 规则一致 |
| 类型不匹配、只读、方法覆盖、删除导出、getter 返回 null | 导出命中即结束，不产生同名扩展。Object.assign 失败前已完成的项保留 |
| 缺失读取、删除不存在的键、更新导出字段 | 不创建扩展存储。无扩展能力的实例不能新增属性 |
| 写 null、多次扩容、删除中间键后重加 | null 仍可枚举，重加的键排在末尾，其余值保持。Object.keys、for in、展开和 JSON 顺序一致 |
| 复合写入右侧删除旧键、建立其他键 | 接收者和键各求值一次，写回重新查槽位，其他属性不被覆盖 |
| 仅 Mage 实现接口，兄弟类 Knight 不实现 | Mage 可追加属性，Knight 拒绝。静态 Type 对象保持冻结，静态字段提供的实例按自身契约处理 |
| 两域显式共享同一 Boss | 两域可见同一 combo。关闭一个域后另一域仍可用，清理两次只移除脚本属性 |

## 四　集成与回归

- [x] **互操作与输出。** [ClrMarshaller](../../src/Runtime/Interop/ClrMarshaller.cs)拒绝隐式包装 NativeType。JSON 循环引用检测使用对象身份。TDoc 对普通宿主类和脚本对象均按显式契约读写，验证字面量、插值、标量、数组、扩展字段及其只读标记。
- [x] **声明与编辑工具。** [声明生成器](../../src/Compiler/Backend/HostExportCatalog.Declarations.cs)输出 Boss 的 hp、hit、phase 各一次，排除 Id、内部字段和运行时追加的 combo。[MCP](../../tests/AuroraScript.Mcp.Tests/NativeApiTests.cs)与[语言服务](../../tests/AuroraScript.LanguageServices.Tests/GlobalDeclarationLanguageFeatureTests.cs)验证查询、补全和定义跳转。
- [x] **示例和用法。** [宿主示例](../../examples/BattleExample.cs)搭配 [BATTLE](../../examples/tests/battle.as) 随默认示例运行，验证两次攻击返回 88、76，combo 为 2，取回同一实例并清除扩展。注册与使用规则见[宿主集成](../docs/host-integration.md#native-instances)。
- [x] **基准。** [性能对照](../../benchmark/native-composition/README.md)分别记录基础路径、两个 double 字段的对象创建、引用往返、已知调用、首次扩展和稳定读写。新 API 探针独立编译。

### Release 验收结果

| 检查 | 通过数 | 跳过数 |
|---|---:|---:|
| 编译器与运行时，.NET 8.0.34 | 1,759 | 0 |
| 编译器与运行时，.NET 9.0.23 | 2,109 | 0 |
| 编译器与运行时，.NET 10.0.16 | 2,109 | 0 |
| MCP | 57 | 0 |
| 语言服务 | 233 | 0 |
| 语言服务器 | 50 | 0 |

独立宿主仅通过本地 NuGet 包引用运行时与生成器，在以上三个运行时和 .NET 11.0.1 上均通过上下文引用身份、TDoc 往返、共享颜色保护、BATTLE 虚分派和扩展清理断言。默认示例通过 12 项检查，两条伤害链均返回 350。重新生成的 `native.global.as` 与[示例声明](../../examples/tests/native.global.as)逐字节一致。

### 示例类型与 TDoc 对照

对照组和当前组都支持普通 NativeType。对照组的五个示例类继承 `ScriptObject`，当前组使用普通 CLR 引用，只有 `Vec2` 选择了动态属性。两组分别从本地 NuGet 包构建独立宿主，使用相同脚本、输入和结果断言。.NET 10 的 `AuroraScript.dll` SHA-256 分别为 `c58d7f78734f8f50d0a85e58f8416e6b98189e315ae052abd801c0c8770e51a0` 和 `0239ca4cf94ea06ec96c12bebbd678207f92ffd35f8fc4f8294da280d759764a`。

Windows x64，i7-13700KF，.NET 10.0.16，Release，OnlyRun，固定同一逻辑处理器，关闭分层编译和服务器 GC。每组 8 个进程，逐轮交换先后顺序。每项预热 6 批、测量 9 批，每批 16,384 次。报告各进程批中位数的中位数，分配取当前线程的托管字节。构造结果写入预分配引用数组。

| 操作 | 对照 ns/次 | 当前 ns/次 | 对照 B/次 | 当前 B/次 |
|---|---:|---:|---:|---:|
| new UserState | 9.59 | 6.38 | 96 | 56 |
| new Vec2 | 8.05 | 6.16 | 80 | 40 |
| new Color | 8.03 | 5.86 | 64 | 24 |
| new DamageSink | 9.30 | 6.86 | 120 | 80 |
| new DamageChain | 8.01 | 5.94 | 80 | 40 |
| Execute 强类型上下文 | 100.10 | 103.22 | 0 | 0 |
| Execute 弱类型上下文 | 112.06 | 140.13 | 0 | 0 |
| Execute 含插值的 Vec2 字面量并调用 length | 144.22 | 129.49 | 80 | 40 |
| TDoc 读取 Vec2 | 594.38 | 425.90 | 920 | 272 |
| TDoc 写出 Vec2 | 536.72 | 545.57 | 96 | 96 |
| TDoc 读取 Color | 173.23 | 144.98 | 224 | 56 |
| TDoc 写出 Color | 100.31 | 97.08 | 56 | 56 |

上下文两项均含一次 `domain.Execute` 和 `x + y`，输入为 3、4，结果为 7。强类型函数使用 `context state as UserState;`，弱类型函数使用 `context bag;`。弱类型访问须在当前引擎查找导出成员，本例多用约 28 ns（25.1%）。频繁访问已知状态时建议声明类型。TDoc 输入为 `Vec2 {x 3, y 4, readonly label "point"}` 和 `Color 0x0102CAFE`，写出使用紧凑格式。脚本字面量为 `tdoc Vec2 { x $(n), y 4 }`，传入 3，长度为 5。

将复测包独立解压后再次运行 8 轮，12 项分配量均与表格一致。强类型上下文从 100.30 ns 变为 100.59 ns，弱类型上下文从 107.32 ns 变为 141.19 ns。两次对照都观察到弱类型读取开销增加，具体耗时随运行环境变化。

### 复测入口

在仓库根目录依次运行。运行时测试项目覆盖 .NET 8、9 和 10。Dynamic 和 OnlyRun 在三个目标上执行，Persistence 与持久化 IL 断言在 .NET 9、10 执行。

```powershell
dotnet test tests/AuroraScript.Tests -c Release
dotnet test tests/AuroraScript.Mcp.Tests -c Release
dotnet test tests/AuroraScript.LanguageServices.Tests -c Release
dotnet test tests/AuroraScript.LanguageServer.Tests -c Release
dotnet build examples/Examples.csproj -c Release
```

宿主与持久化脚本应使用同一版本的运行时和生成器重新编译。
