# XML 文档 API

`XML` 是内置类型。`XML.parse` 读取字符串，`XML.create` 创建带根元素的文档，`XML.stringify` 输出字符串。`XmlDocument` 管理根元素，`XmlElement` 负责导航和修改。脚本可直接调用这些接口。

## 读取重复元素

`XML.parse` 接收 XML 文本。`doc.root` 是根元素，`child` 进入下一层，`next` 在同一层继续查找。下面的示例将两个商品的数量相加，结果为 `5`。

```as
@module(TEST);

export func run() Number {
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

`doc` 可推导为 `XmlDocument`，`item` 可推导为 `XmlElement`。`child` 和 `next` 在查找结束时返回 `null`。按顺序读取同名元素时，可以直接遍历，省去中间数组。

属性和文本均保留字符串语义。例如商品编号 `"0012"` 保留前导零。示例假设 `qty` 是有效数值。处理外部数据时，先用 `hasAttribute` 区分缺失属性和空值，再按业务规则检查数值及范围。

## 创建和写出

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

`appendText` 和 `setAttribute` 接受原始字符串，写出时自动转义。`XML.stringify(doc)` 省略 XML 声明，保留已有空白。`XML.stringify(doc, true)` 用于阅读，缩进时应保留混合内容和 `xml:space="preserve"` 范围内的空白。需要保存文件时由调用方指定编码。

## 命名空间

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

`<book xmlns="urn:book"><title>Sea</title></book>` 和 `<b:book xmlns:b="urn:book"><b:title>Sea</b:title></b:book>` 都返回 `"Sea"`。匹配依据是本地名和命名空间 URI，区分大小写。省略 URI 表示空命名空间。无前缀属性通常使用空命名空间。查找带命名空间的属性时传入它自己的 URI。

## 接口签名

以下签名展示内置成员及其默认值。元素名称与属性名称均区分大小写。

```as
/// XML 文档工厂和序列化入口。
declare type XML {
    /// 解析一个含单一根元素的完整 XML 文档。
    /// @param text XML 文本。
    /// @returns 包含根元素的文档。
    static func parse(String text) XmlDocument;
    /// 创建指定根元素的文档。
    static func create(String localName, String namespaceUri = "") XmlDocument;
    /// 写出 XML 字符串。
    /// @param indented 是否添加便于阅读的缩进。
    static func stringify(XmlDocument doc, Boolean indented = false) String;
}

/// 通过 XML.parse 或 XML.create 获取。
declare type XmlDocument {
    /// 文档唯一的根元素。
    const XmlElement root;
}

/// 表示文档中的一个元素。
declare type XmlElement {
    /// 不含前缀的元素名。
    const String localName;
    /// 元素的命名空间 URI。
    const String namespaceUri;
    /// 按文档顺序连接自身及后代的文本和 CDATA。空元素返回空串。
    const String text;

    /// 查找首个匹配的直接子元素。无参数时取首个子元素。
    /// @returns 匹配的元素，缺失时返回 null。
    func child(String localName = "", String namespaceUri = "") XmlElement;
    /// 查找后续匹配的兄弟元素。无参数时取下一个兄弟元素。
    /// @returns 匹配的元素，缺失时返回 null。
    func next(String localName = "", String namespaceUri = "") XmlElement;

    /// 判断属性是否存在，包含值为空串的属性。
    func hasAttribute(String localName, String namespaceUri = "") Boolean;
    /// 获取属性值，缺失时返回空串。
    func getAttribute(String localName, String namespaceUri = "") String;
    /// 创建或更新属性。
    func setAttribute(String localName, String value, String namespaceUri = "") void;
    /// 移除属性，缺失时保持原样。
    func removeAttribute(String localName, String namespaceUri = "") void;

    /// 在末尾创建子元素并返回新元素。
    func appendElement(String localName, String namespaceUri = "") XmlElement;
    /// 在现有内容末尾追加纯文本。
    func appendText(String value) void;
    /// 替换纯文本或 CDATA。包含子元素、注释或处理指令时抛错。
    func setText(String value) void;
    /// 从父元素移除当前元素。根元素禁止移除。
    func remove() void;
}
```

## 修改与错误处理

- 对 `<p>A<b>B</b>C</p>`，`p.text` 为 `"ABC"`。修改加粗部分时，对 `p.child("b")` 调用 `setText`。读取 `text` 会遍历子树，重复使用同一结果时可保存到局部变量。
- `child()` 和 `next()` 只返回元素，跳过文本、注释和处理指令。删除当前元素前先保存 `next()` 的返回值。多次定位到同一个元素应获得相同的脚本引用。
- 本地名使用合法的 XML 名称，不含前缀。空名称与非空 URI 的组合无效。由写出器管理命名空间声明。
- 解析器拒绝 DTD、外部资源和超出宿主额度的输入。无效 XML 应给出操作名、行号和列号。输入字符串按文档内容处理，文件与网络读取由调用方完成。

## 从 HTML 片段读取列表

仓库示例 `examples/tests/pcplay.as` 提供两个手动入口。`PCPLAY.main()` 通过 `http.get` 读取一页游戏列表，`PCPLAY.printGames(html)` 处理传入的网页源码。示例宿主通过 `NativePackages.HttpClient` 启用 `http` 包。控制台输出标题、缩略图地址、详情页地址和发布时间。

`XML.parse` 要求格式良好的 XML。示例先提取页面中的 `article` 片段，补齐 `img` 等空元素的结束符，处理实体和裸 `&` 字符，再使用 `child()`、`next()`、`text` 和 `getAttribute` 导航。懒加载图片优先读取 `data-src`。这套转换适用于该站点的卡片结构，遇到其他 HTML 结构时应按实际标记调整。

## 资源限制

宿主可以通过 `RuntimeOptions.XmlLimits` 调整文档额度。创建文档时保存该引擎的限制。写出时同时遵守文档和当前引擎的输出限制。

| 配置 | 默认值 | 含义 |
|---|---:|---|
| `MaxInputCharacters` | 4194304 | 输入字符串的 UTF-16 代码单元数 |
| `MaxOutputCharacters` | 8388608 | 转义和缩进后输出的 UTF-16 代码单元数 |
| `MaxDepth` | 128 | 根元素深度为 1，配置范围为 1 至 512 |
| `MaxNodes` | 100000 | 包括元素、属性、文本、空白、CDATA、注释和处理指令 |
| `MaxAttributesPerElement` | 256 | 每个元素允许的属性数量，包含输入中的命名空间声明 |

```csharp
using AuroraScript;

var options = EngineOptions.Default.WithRuntime(runtime =>
    runtime.XmlLimits = runtime.XmlLimits with { MaxDepth = 64, MaxNodes = 20000 });
var engine = new AuroraEngine(options);
```

## MCP 查询

- `aurora_get_guidance(topic=xml)` 返回完整脚本、入口和预期结果。
- `aurora_get_document(id=xml)` 或 `aurora://docs/xml` 返回本文。
- `aurora_get_runtime_api(path=XML.parse)` 查询静态接口。用 `XmlDocument.root`、`XmlElement.child` 和 `XmlElement.getAttribute` 查询实例成员。
- `aurora_run_script` 可直接运行受信任的 XML 示例。对外部数据先检查必填元素、属性和取值范围。
