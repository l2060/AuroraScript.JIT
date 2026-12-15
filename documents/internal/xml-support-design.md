# AuroraScript XML 文档支持设计

## 目标

脚本通过内置 `XML` 读取、创建、修改和输出 XML 1.0 文档。`XML.parse` 接受字符串，返回具有确定成员的 `XmlDocument`。元素和属性的具体名称由文档决定，脚本通过方法查找。宿主通过引擎选项限制资源用量。

典型场景包括配置文件、游戏数据表和接口报文。使用单个内存文档处理数据。文件访问、网络请求和字符编码转换由调用方负责。

## 脚本用法

### 读取重复元素

```as
@module(TEST);
export func totalQuantity() Number {
    const doc = XML.parse('<items><item qty="2"/><item qty="3"/></items>');
    var item = doc.root.child("item");
    var Number total = 0;
    while (item != null) {
        total += Number(item.getAttribute("qty"));
        item = item.next("item");
    }
    return total;
}
```

此示例的输入保证每个 `qty` 都是有效数值，结果为 `5`。实际业务在转换前检查必填属性，转换后按业务规则验证数值范围。`"0012"`、`"false"` 和大整数原文保持字符串。

### 创建和修改

```as
export func buildConfig() String {
    const doc = XML.create("config");
    const server = doc.root.appendElement("server");
    server.setAttribute("port", "8080");
    server.appendElement("name").appendText("A & B");
    return XML.stringify(doc);
}
```

```xml
<config><server port="8080"><name>A &amp; B</name></server></config>
```

### 命名空间和空值

```as
export func readTitle(String input) String {
    const XmlDocument doc = XML.parse(input);
    const XmlElement title = doc.root.child("title", "urn:book");
    if (title == null) {
        return "";
    }
    return title.text;
}
```

`<book xmlns="urn:book"><title>Sea</title></book>` 和 `<b:book xmlns:b="urn:book"><b:title>Sea</b:title></b:book>` 均返回 `"Sea"`。

## 脚本 API

| 脚本成员 | 返回类型 | 契约 |
|---|---|---|
| `XML.parse(String text)` | `XmlDocument` | 解析一个包含单个根元素的完整文档 |
| `XML.create(String localName, String namespaceUri = "")` | `XmlDocument` | 创建带根元素的文档 |
| `XML.stringify(XmlDocument doc, Boolean indented = false)` | `String` | 输出 XML 字符串，默认保留已有空白，不追加缩进 |
| `doc.root` | `XmlElement` | 只读，始终存在 |
| `element.localName`、`element.namespaceUri` | `String` | 元素本地名和命名空间 URI |
| `element.text` | `String` | 按文档顺序连接本元素和后代的文本与 CDATA，空元素返回空串 |
| `element.child(String localName = "", String namespaceUri = "")` | `XmlElement` | 第一个匹配的直接子元素，缺失返回 `null` |
| `element.next(String localName = "", String namespaceUri = "")` | `XmlElement` | 当前元素之后的首个匹配兄弟元素，缺失返回 `null` |
| `element.hasAttribute(String localName, String namespaceUri = "")` | `Boolean` | 判断属性是否存在 |
| `element.getAttribute(String localName, String namespaceUri = "")` | `String` | 返回属性值，缺失返回空串。通过 `hasAttribute` 区分空值和缺失 |
| `element.setAttribute(String localName, String value, String namespaceUri = "")` | `void` | 写入或更新属性，由写出器进行转义 |
| `element.removeAttribute(String localName, String namespaceUri = "")` | `void` | 删除指定属性，缺失时无操作 |
| `element.appendElement(String localName, String namespaceUri = "")` | `XmlElement` | 在末尾创建子元素，返回新元素 |
| `element.appendText(String value)` | `void` | 在末尾追加纯文本，保留已有子节点 |
| `element.setText(String value)` | `void` | 替换纯文本或 CDATA 内容。存在子元素、注释或处理指令时抛错，防止误删结构 |
| `element.remove()` | `void` | 移除当前非根元素，已有引用仍可读取。删除遍历时先保存 `next()` |

### 查找和修改规则

- `child()` 和 `next()` 按文档顺序遍历所有元素，跳过文本、注释和处理指令。传入名称时精确匹配本地名和 URI，区分大小写。空名称配非空 URI 视为无效参数。
- 默认 URI 为空。命名空间由 URI 确定。写入方法接受合法 XML 本地名，拒绝带冒号的名称。对带 URI 的属性复用有效前缀或生成无冲突前缀。保留 `xml` 的标准绑定，禁止用普通属性方法修改 `xmlns`。
- 多次导航到同一底层元素返回同一个脚本对象。文档保持树形结构，新增元素只从当前元素创建。
- `const` 固定变量绑定，元素的内容可通过方法修改。`XmlDocument` 和 `XmlElement` 从工厂与导航方法获得，不公开脚本构造函数。
- 对 `<p>A<b>B</b>C</p>`，`p.text` 返回 `"ABC"`，`p.child("b").text` 返回 `"B"`。序列化保留文本和元素的交错顺序。`p.text` 的读取成本与子树大小相关，循环中应缓存需要重复使用的结果。

## 文档语义

保留元素顺序、重复节点、命名空间、空白文本、注释、处理指令与 CDATA。返回的字符串省略 XML 声明，字符编码由最后写入字节流的调用方选择。允许引号、实体写法、空元素写法及前缀表现发生变化。回读验收比较节点和数据语义。

默认输出关闭自动缩进。`indented = true` 只对可安全缩进的元素结构增加排版空白，保留混合内容、已有的有意义空白及 `xml:space="preserve"`。缩进输出适合阅读，数据往返使用默认模式。

## 运行时与推导

XML 的脚本入口、文档对象、元素对象和读写实现集中在 `src/Runtime/Builtin/`，统一使用 `AuroraScript.Runtime.Builtin` 命名空间。

| 位置 | 职责 |
|---|---|
| `src/Runtime/Builtin/XmlSupport.cs` | `[NativeType("XML")]` 导出 `parse`、`create` 和 `stringify`，通过隐藏参数 `ScriptContext` 读取宿主限制 |
| `src/Runtime/Builtin/ScriptXmlDocument.cs` | `[NativeType("XmlDocument")]` 封装 `System.Xml.XmlDocument`，以 `[Export("root", IsGetter = true)]` 返回 `ScriptXmlElement` |
| `src/Runtime/Builtin/ScriptXmlElement.cs` | `[NativeType("XmlElement")]` 封装元素导航、只读属性和受控修改 |
| `src/Runtime/Builtin/ScriptXmlSerializer.cs` | 统一读取、写出、额度检查和异常处理 |
| `src/AuroraEngine.cs` | 注册三个内置类型，保持类型名和导出名一致 |
| `src/EngineOptions.cs` | 在运行时选项提供宿主级只读额度配置 |
| `documents/schema/runtime-api.json` | 提供默认内置 API 的签名和双语说明，供语言服务与 MCP 使用 |

使用现有 NativeType 导出生成器和 `HostExportCatalog`。`ParseCore` 的 CLR 返回类型为 `ScriptXmlDocument`，`GetRoot`、`Child`、`Next` 返回 `ScriptXmlElement`。这样推导信息可沿 `XML.parse(text).root.child("item")` 传递。脚本对可缺失的元素显式检查 `null`。动态入口与直接调用共用同一个实现和异常规则。

所有公开成员使用 `[ScriptDoc]` 描述缺失行为、命名空间和修改副作用。默认内置 API 进入运行时目录。宿主的 `native.global.as` 只包含该宿主选择的应用类型。XML 功能无需新增语法、专用 IL 指令或脚本工程元数据文件。

## 解析、分配和限制

1. 用 `StringReader` 包装输入，`XmlReader.Create` 使用文档模式、`DtdProcessing.Prohibit`、`XmlResolver = null`、`CheckCharacters = true` 和 `MaxCharactersInDocument`。`XmlDocument` 同时设置 `PreserveWhitespace = true` 和 `XmlResolver = null`。保留文本与注释。输入字符串始终作为 XML 内容处理。
2. 读取时逐节点检查深度、节点数和单元素属性数，在超限节点进入文档树之前中止。计数包含属性、文本、注释和处理指令。以受限读取器驱动一次 DOM 加载。写入和追加操作也检查额度，失败时保持已有数据。
3. 以单份 `System.Xml.XmlDocument` 保存树。按需包装脚本访问的元素，在对应 DOM 元素上缓存脚本包装引用，重复访问同一元素时返回同一个对象。文档只读遍历沿 `FirstChild` 和 `NextSibling` 前进，避免为每次查询构造 `ScriptArray`、字典或迭代器。用基准验证首次访问和重复访问的分配。
4. 使用 `XmlWriter` 和有长度上限的文本输出，统一处理转义与非法字符。输入文本和输出字符串直接走字符路径。普通 XML 标签和属性始终作为数据处理，禁止通过解析构造宿主类型或执行脚本。
5. 默认上限为输入 4 Mi 字符、输出 8 Mi 字符、深度 128、总节点 100000、单元素属性 256。按 UTF-16 代码单元计量字符串。宿主通过 `RuntimeOptions.XmlLimits` 调整。
6. 解析错误转为 `AuroraRuntimeException`，附操作名、行号、列号和简要原因。额度错误指出超限项。输出和修改失败分别标记对应的 XML 操作，避免回显整个文档。

平台参考可查阅 [Microsoft XML 读取安全规则](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/quality-rules/ca3075)、[读取字符上限](https://learn.microsoft.com/en-us/dotnet/api/system.xml.xmlreadersettings.maxcharactersindocument) 和 [XmlDocument 的空白保留设置](https://learn.microsoft.com/en-us/dotnet/api/system.xml.xmldocument.preservewhitespace)。

## 验收范围

1. **读取和类型推导**。实现受限读取、三个内置类型、导航、属性和只读文本。覆盖显式类型、推导变量和动态参数，验证同一输入的结果、缺失值和异常一致。
2. **创建、修改和写出**。覆盖同名节点、混合内容、空属性、特殊字符、中文、CDATA、注释、命名空间、根节点限制及修改失败后的数据完整性。验证 `parse → stringify → parse` 语义一致。
3. **开发工具和发布**。补齐内置签名、VS 悬停、补全、定义跳转、MCP 指南与可执行示例。验证 `doc.root.child("item").getAttribute("qty")` 的完整提示链。
4. **专项验证**。每个阶段覆盖禁止 DTD、畸形文档、过深结构、超大文本和超限属性。用同一批小配置和大量重复元素分别测量解析、单次遍历、重复遍历及输出的时间与分配量。对照直接使用 .NET DOM 的成本，单独报告脚本包装开销。

读取和写出以单个 XML 1.0 文档为单位。
