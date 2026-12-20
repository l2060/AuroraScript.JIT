# NativeType 的业务继承与可选动态属性

[使用示例](../../examples/BattleExample.cs) · [实施与验收](native-type-composition-tasks.md) · [运行时实测](../../benchmark/native-composition/README.md)

宿主保留业务基类。普通 `[NativeType]` 只开放显式导出的成员。需要由脚本给实例追加数据的类实现 `AuroraScript.Hosting.IDynamicExtensible`。两者的已知成员走相同的强类型调用路径。

| 宿主需求 | 选择 | 实例成本 |
|---|---|---|
| 向脚本提供坐标、伤害参数等强类型数据 | 普通 `[NativeType]` | 生成器不增加实例字段 |
| 允许脚本追加、读取、更新和删除自有数据属性 | 普通 `[NativeType]` 实现 `IDynamicExtensible` | 一个初始为 null 的私有引用，首次成功新增属性时才分配存储 |
| 需要原型、冻结或现有脚本对象行为 | 沿用 `ScriptObject` 派生类型 | 保留现有布局和行为，不生成第二份存储 |

生成器面向公开、顶层、非泛型、非静态的 `partial class`。结构体和无法参与生成的第三方类不在支持范围内。宿主可以直接将已注册的业务对象用作 `UserState`。具体类型实现 `INativeTypedDocument` 即可选择 TDoc 支持。

## 宿主用法

```csharp
using AuroraScript.Hosting;

namespace Game;

public abstract class Entity
{
    public int Id { get; init; }
}

[NativeType("Vec2")]
public sealed partial class Vec2
{
    [Export("x")] public double X;
    [Export("y")] public double Y;
}

[NativeType("Actor")]
public partial class Actor : Entity, IDynamicExtensible
{
    [Export("hp")] public int Hp = 100;
    [Export("hit")] public virtual int Hit(int damage) => Hp -= damage;
}

[NativeType("Boss")]
public sealed partial class Boss : Actor
{
    [Export("phase")] public int Phase = 1;
    public override int Hit(int damage) => base.Hit(damage / 2);
}
```

在 `WithCompiler` 中优先用 `compiler.AddNativeType<Vec2>().AddNativeType<Actor>().AddNativeType<Boss>()`，由选项快照检查注册集合。宿主创建实例，无需向脚本开放构造函数。下面假设引擎已经加载 `BATTLE` 模块并创建域。

```csharp
var boss = new Boss();
var target = engine.ToNativeDatum(boss);
var first = domain.Execute("BATTLE", "strike", target);
var second = domain.Execute("BATTLE", "strike", target);
```

```as
@module(BATTLE);

export native func strike(Actor target) int32 {
    if (target.combo == null) target.combo = 0;
    target.combo += 1;
    return target.hit(24);
}
```

两次调用分别返回 88 和 76，`boss.Hp` 为 76，`combo` 为 2。把 `Boss` 作为 `Actor` 传入保留虚方法分派。若连击计数成为频繁访问、每个角色都需要的数据，直接导出 `[Export("combo")] public int Combo;`，脚本仍用 `target.combo`。

[示例脚本](../../examples/tests/battle.as)还导出 `pass` 与 `combo`，供宿主验证原始引用和回池清理。Dynamic、OnlyRun 和支持的 Persistence 模式共用[同一组行为断言](../../tests/AuroraScript.Tests/NativeCompositionTests.cs)。

### 宿主入口

| 调用 | 约定 |
|---|---|
| `engine.ToNativeDatum(boss)` | 按当前引擎注册表检查实际类型，成功时保存原始引用。脚本 null 沿用 `ScriptDatum.Null` |
| `value.TryGetNative<Actor>(out var actor)` | 提取脚本返回的宿主引用。派生实例可按基类取回，null 或类型不匹配返回 false。成功时与传入实例引用相同 |
| `engine.ClearDynamicMembers(boss)` | 回池前断开该实例的扩展存储，保留导出的业务状态。对尚无扩展数据的可扩展实例重复调用不分配 |

## NativeType 与 CLR 互操作的边界

`NativeType` 表示类型的导出契约。`ValueKind.NativeObject` 是共享的 [ScriptDatum 存储标签](../../src/Runtime/ValueKind.cs)，专用于直接保存普通 NativeType 实例的 CLR 引用，无需创建包装类。[`ClrInstanceObject`](../../src/Runtime/Interop/ClrInstanceObject.cs) 是现有的 CLR 互操作代理类。两条路径都可能有编译期已知的接收者，也都可能在运行时才得到成员名。

例如上面的 `boss` 进入 Datum 后，`Kind` 为 `ValueKind.NativeObject`，脚本 `typeof` 仍返回 `"Boss"`。现有继承 `ScriptObject` 的 NativeType 保留各自的存储标签。因此不能用 `Kind == ValueKind.NativeObject` 判断一个类型是否已注册为 NativeType。

| 维度 | 普通 NativeType 实例 | ClrInstanceObject |
|---|---|---|
| 脚本可见范围 | 当前引擎选中的 NativeType 导出表，外加实例可选的脚本扩展键 | CLR 互操作配置允许访问的 CLR 成员，由 [ClrTypeDescriptor](../../src/Runtime/Interop/ClrTypeDescriptor.cs) 按名称解析并缓存 |
| 表示 | 强类型位置保留原始 CLR 引用，进入 Datum 时用一个共享的存储标签 | `ScriptObject` 派生的代理持有 `Instance` 和 `Descriptor` |
| 已知调用 | 按已验证的导出契约生成直接 IL | [CLR 发射器](../../src/Compiler/Backend/Emission/TypedCilEmitter.ClrTypes.cs) 对可确定的目标也有直调路径 |
| 未知键 | 先查实际类型的导出，未命中才考虑扩展 | 代理查找 getter、方法或 setter，查找失败不会自动建立脚本扩展键 |

例如 `Actor a` 持有 Boss 时，`a.hit(24)` 可以直接虚调用，`a[key]` 可以运行时解析。两者都受 NativeType 契约约束。即使 CLR 中 `Entity.Id` 是 public，`a["Id"]` 也不能读到它。NativeType 的弱类型访问、宿主返回、未注册对象和失败的类型转换均不得自动转入 [ClrMarshaller](../../src/Runtime/Interop/ClrMarshaller.cs) 的通用包装分支。原有显式 CLR 互操作入口继续按自身配置工作。

## 注册时约束类型

生成器为宿主类补充现有的 [IAuroraNativeInstance](../../src/Runtime/Types/IAuroraNativeInstance.cs)、注册方法和导出元数据。普通类只需声明 `[NativeType]` 和 `partial`。生成器检查同一轮的引用类型时直接读取符号上的标注。

| 入口 | 检查时机与责任 |
|---|---|
| [AddNativeType<T>()](../../src/EngineOptions.cs) | 使用 `where T : class`，去重后在选项快照中检查注册资格。允许抽象基类，无 `new()` 要求 |
| `WithNativeTypes(params Type[])`、`CompilerOptions.NativeTypes` | 设置类型列表时检查每个声明、重复项、脚本名和所需基类 |
| `AddNativeTypes(assembly)` | 只收集可选的公开宿主类，忽略无关类型，去重后按完整选择集检查基类 |

[配置检查](../../src/Hosting/NativeExportType.cs)要求类型自身声明 `[NativeType]`，具有合法的类型形状和本类型生成的 `Register` 签名。值接收者、包和引擎内置类型各自有独立的注册入口。[目录构建](../../src/Compiler/Backend/HostExportCatalog.cs)核对生成元数据、脚本名和继承成员。手写标记和注册方法不足以获得脚本访问权限。以 `Elite : Actor` 为例，未标注的 Elite 可按 Actor 传参，显式 `AddNativeType<Elite>()` 在配置阶段失败。

导出成员的声明类型也要有脚本契约。例如 `Actor.Some` 的 CLR 类型是一个独立的普通类 `ActorSome`。如果该类没有标注 `[NativeType]`，字段和 getter 导出都会触发生成器错误 `AURORAEXP002`，不会在 `native.global.as` 中自动生成 `Object some`。要把这个实例交给脚本，可将 `ActorSome` 标为 `[NativeType("ActorSome")]` 并注册。仅由宿主提供的实例无需导出构造函数。

## IDynamicExtensible 只声明动态能力

```csharp
namespace AuroraScript.Hosting;

public interface IDynamicExtensible { }
```

宿主无需实现字典、拦截器、原型或读写回调。仅实现接口不会注册类型，也不会开放其他 CLR 成员。现有 `IAuroraNativeInstance` 由生成器使用，负责限制 CLR 反射兜底。接口只影响已选择的普通 NativeType 实例。静态类型对象保持冻结，不能对 `Actor.combo` 赋值。静态字段返回的 Actor 实例仍可使用 `player.combo`。

具体类可选择导出公开构造函数以支持脚本 `new`。只由宿主创建的实例无需导出构造函数。旧 `ScriptObject` 类型已有动态属性，重复声明接口会得到生成器警告 `AURORAEXP004`。

### 继承规则

- 按基类到派生类合并实例导出。每个脚本名只解析到一个成员契约。真正的 `override` 继承原名和调用约定，通过 CLR 虚分派执行。用 `new` 遮蔽同一脚本名、改变契约或让字段和方法重名，在生成或注册时报告双方声明。构造函数和静态导出不随实例表继承。
- 业务基类无需标注。显式导出的基类和派生类需要一起注册，缺失在构建时报告，不自动扩大开放范围。没有标注的业务子类沿用最近的 NativeType 基类契约，可重写方法，不能凭公共成员扩大脚本接口。已标注但未注册的类型进入脚本时拒绝。
- 沿继承链首次具备扩展能力的 NativeType 声明存储，派生类型复用同一访问器。基类未选择扩展时，某个派生类可以独立选择，兄弟类不受影响。类型元数据按引擎选择集构建，生成器、编译器、运行时和声明工具使用同一导出契约。

## 访问规则

1. **已证明的导出成员直接访问。** 编译器已知接收者类型、成员和参数契约时，字段使用 `ldfld`、`stfld`，方法及访问器使用直接调用或 `callvirt`。开启扩展不增加接口探测、属性查表或包装。保留必要的空值、整数范围、只读及求值顺序检查。动态值写入强类型字段仍须在写入前验证。
2. **其余访问先解析实际类型的导出。** 点号、计算键、弱类型别名、`Object.assign` 和复合写入共用同一优先级。命中导出后即结束解析，即使读到 null、成员只读或值校验失败，也不能继续尝试创建同名扩展。数值索引沿用 `IAuroraNativeIndexer`。普通 CLR 反射查找不参与兜底。
3. **只有未命中的名字才查扩展。** 扩展键按 Ordinal 比较。缺失读返回 null，写入 null 仍保留键，删除才移除键。关闭扩展的对象拒绝新增。编译期已能证明目标无此成员且不可扩展时，对拼错的点号成员给出诊断。类型仍有可能由派生类补充成员时保留运行时解析。

关键反例是 `Actor a` 实际指向 `Boss`。执行 `a["phase"] = 2` 必须写入 `Boss.Phase`。即使静态类型没有 `phase`，编译器也不能直接在扩展区中建立该键。只有确知实际类型，或经过等价的类型保护后，才可跳过这一步。

| 操作 | 普通宿主引用的约定 |
|---|---|
| `target["hp"] = "bad"`、覆盖方法、删除导出 | 拒绝，原值不变。生成器拒绝普通类的可替换导出方法，旧模型的 `Writable` 语义保留 |
| `var f = target.hit` 再调用 | 绑定原接收者，保持虚分派。只在方法作为值取出时才需要绑定对象 |
| `Object.keys`、`for in`、展开和 JSON | 先按导出表列出可枚举成员，再按插入顺序列出扩展键，不重复、不暴露内部字段 |
| `Object.assign` | 逐项按普通写入规则执行，失败项不产生第二份值，已成功的项保持生效 |
| `Object.freeze`、以宿主对象为原型、克隆宿主实体 | 明确拒绝。宿主仍可修改业务对象。需要完整原型和冻结语义时继续使用 ScriptObject |
| TDoc | 已注册的具体宿主类实现 `INativeTypedDocument` 后可以读写。对象形式可通过 `WriteDynamicMembers` 和 `DefineDynamicMember` 保留扩展字段和只读标记 |

## 实现边界

**存储。** 生成器在首次选择扩展的类上添加一个私有字段和访问器。以 `Actor` 为例，生成代码的核心如下。

```csharp
[System.NonSerialized] private object __auroraExtensions;

private static ref object __GetExtensionSlot(object receiver)
    => ref ((Actor)receiver).__auroraExtensions;
```

注册时按声明类型一次绑定访问器，派生描述符复用。字段只容纳运行时内部的扩展容器，宿主无须引用内部类型。该入口不进入脚本导出表。[扩展容器](../../src/Runtime/Property/NativeDynamicFields.cs)只持有 `HiddenClass` 和 `ScriptDatum[]`，复用现有名称、槽位和删除顺序规则，不维护第二套字典或原型。

读缺失键、删除不存在的键、写已导出的字段均不创建容器。首次写先验证，再建立容器和初始两槽数组。删除清空原槽，释放引用。删除最后一个键时断开容器。复合赋值只求值一次接收者和键，右侧可能重入并删键或改形，提交前重新确认槽位。

**生命周期。** 扩展数据跟随宿主实例。两个域显式共享同一个实例时，扩展也共享，域销毁不会清空别人正在用的数据。宿主负责串行修改。同一对象跨信任边界使用时，把各域私有状态保存在各自的脚本对象中。对象池归还前，在旧脚本引用已失效后调用 `engine.ClearDynamicMembers(actor)`，仅断开扩展引用，保留业务字段。清理不能撤销仍在外部保存的别名。注意长寿命对象保存闭包可能延长脚本状态的生命周期。宿主浅复制也会复制引用，副本应在使用前断开扩展。

**值边界。** 强类型局部和参数保持原始 CLR 引用。在数组、脚本字段、闭包、返回值等值边界，普通 NativeType 实例共用 `ValueKind.NativeObject`，沿用 `ScriptDatum` 的 `reference + payload` 布局，保留对象位。null 仍为原空值。使用引用相等及身份哈希，避免业务对象的可变 `Equals/GetHashCode` 影响脚本键。类型名来自最近的 NativeType 声明，脚本可见性由当前引擎的注册表控制。不得把某个引擎私有的类型编号写进可跨引擎传递的值。

现有 `ScriptDatum.Object`、`ToObject`、`TryGetScriptObject` 保留签名。遇到新标签时，`.Object` 返回 null，`TryGetScriptObject` 返回 false，`ToObject` 报清晰的类型错误。脚本 `Object` 契约接受新标签，值通过 Datum 保留。C# 参数明确声明为 `ScriptObject` 时拒绝普通宿主引用。

[类型边界发射](../../src/Compiler/Backend/Emission/TypedCilEmitter.Boundaries.cs)以 `StackValueKind.NativeObject` 区分普通 CLR 引用与旧 `ScriptObject`。弱类型访问使用[已绑定的导出表](../../src/Runtime/NativeMembers.cs)。调用方法时可直接传入接收者和参数 Span，取出方法值时才绑定接收者。已知成员的[直接 IL](../../src/Compiler/Backend/Emission/TypedCilEmitter.NativeObjects.cs)不经过扩展查找。

**引擎边界。** 宿主传参、返回值和容器取值按接收引擎确认可见性，在接触具体引用时检查，避免预先遍历整个对象图。每个引擎只缓存上次命中的不可变类型描述，不保留对象引用。非密封返回类型还需检查实际类型，避免宿主返回未选中的标注子类。

**上下文。** `ScriptContext.UserState`、`ScriptDomain.UserState` 和相关入口通过 `object` 传递原始引用。引擎接收 `ScriptObject` 或已注册的普通 NativeType，允许空状态。调用帧保存和恢复引用，归还上下文时清空该引用。`context ... as` 将状态转换为注册的宿主类型，已知字段和方法可直调。未指定类型时按原有成员规则访问。

**TDoc。** 具体类型通过 `INativeTypedDocument` 声明持久化契约。引擎按类型绑定构造工厂，脚本字面量保留 CLR 引用。宿主读写使用 `ToNativeDatum` 和 `TryGetNative<T>`。需要保存扩展字段的普通类同时实现 `IDynamicExtensible` 并在对象形式的读写函数中显式选择这些字段。共享颜色常量由示例自身的通道写入方法保护，克隆结果可修改。

## 存储实验与选择依据

基于 `e0e612d` 的运行时做独立 C# 实验。Windows x64，i7-13700KF，.NET 10.0.16，Release。对象含两个 `double`，创建后放入预分配引用数组避免消除。扩展统一用 `combo`，候选方案共用同一段 `HiddenClass` 和 `ScriptDatum[]` 读写代码。预热 6 批，测 7 批，每批 32,768 次。固定单核，在 5 个进程中交替正序和逆序，报告批中位数的中位数。分配按当前线程托管字节统计。

| 存储方式 | 创建时 B/实例 | 1/8 实例扩展时平均 B/实例 | 每个实例首次扩展后合计 B/实例 | 读命中 ns | 写后读 ns |
|---|---:|---:|---:|---:|---:|
| 普通类 | 32 | — | — | — | — |
| 继承 ScriptObject | 80 | 87 | 136 | 5.55 | 23.58 |
| **单引用，预绑定访问器** | **40** | **51** | **128** | **5.02** | **12.56** |
| 内嵌两个引用，直接访问 | 48 | 55 | 104 | 2.72 | 4.81 |
| 域内弱表 | 32 | 48.03 | 160.04 | 8.98 | 20.45 |

创建及写后读的校验和均为 536887296。命中读取轮转 256 个实例，校验和为 4210688。稳定读写均为 0 B/次。单引用直接访问容器时，读和写后读为 2.99 和 5.58 ns，表中计入了预绑定访问器的开销。关闭 JIT 分层后单引用写后读为 11.55 ns，旧模型为 9.90 ns。旧模型执行了更完整的属性检查。数据只说明存储成本，不代表脚本端到端加速，也没有涵盖绑定、键冲突和跨域校验。

在这组布局和初始容量下，设首次扩展的实例比例为 p，单引用平均分配为 `40 + 88p`，内嵌两个引用为 `48 + 56p`，在 25% 时相等。单引用适合偶尔扩展的对象，代价是首次写入多分配一个容器。若游戏中几乎每个实例都频繁使用同一键，优先导出强类型字段。若真实负载以大量不同扩展键为主，再用该负载复核内嵌存储。保留一个公开接口和一种生产存储策略。

## 完整运行时验证

[基准与原始样本](../../benchmark/native-composition/README.md)使用真实生成器、脚本执行入口、成员解析和扩展存储。该对照单独报告首次扩展、稳定读写和域调用成本。日常回归参见[验收清单](native-type-composition-tasks.md)。
