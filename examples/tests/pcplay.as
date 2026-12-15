@module(PCPLAY);
import http from 'http';

// 手动入口 PCPLAY.main()。只读取列表首页，宿主需启用 NativePackages.HttpClient。
const PAGE_URL = "https://www.gamer520.com/pcplay";

// 页面是 HTML。只对游戏卡片补齐空元素结束符，保留 XML 实体并转义裸 &。
func parseCard(String html) XmlElement {
    const fragment = html
        .replace(/<(img|br|hr)\b([^>]*?)\s*\/?>/gi, "<$1$2 />")
        .replace("&nbsp;", "&#160;")
        .replace(/&(?!(?:amp|quot|apos|lt|gt|#\d+|#x[\da-fA-F]+);)/g, "&amp;");
    return XML.parse(fragment).root;
}

// 按文档顺序搜索后代，跳过空白文本、注释和其他非元素节点。
func findElement(XmlElement parent, String name) XmlElement {
    var node = parent.child();
    while (node != null) {
        if (node.localName == name) {
            return node;
        }
        const found = findElement(node, name);
        if (found != null) {
            return found;
        }
        node = node.next();
    }
    return null;
}

func pageUrl(String path) String {
    if (path.startsWith("//")) {
        return "https:" + path;
    }
    if (path.startsWith("/")) {
        return "https://www.gamer520.com" + path;
    }
    if (path.startsWith("https://") || path.startsWith("http://")) {
        return path;
    }
    return "";
}

func printGame(XmlElement card) Boolean {
    const heading = findElement(card, "h2");
    if (heading == null || !heading.getAttribute("class").contains("entry-title")) {
        return false;
    }
    const link = heading.child("a");
    if (link == null) {
        return false;
    }

    var String title = link.text.trim();
    if (title == "") {
        title = link.getAttribute("title").trim();
    }
    if (title == "") {
        return false;
    }

    // 懒加载图片的 src 可能是占位图，真实地址在 data-src。
    const image = findElement(card, "img");
    var String thumbnail = "";
    if (image != null) {
        thumbnail = pageUrl(image.getAttribute("data-src"));
        if (thumbnail == "") {
            thumbnail = pageUrl(image.getAttribute("src"));
        }
    }
    const time = findElement(card, "time");
    var String publishedAt = "";
    if (time != null) {
        publishedAt = time.getAttribute("datetime");
    }

    console.log("标题", title, "缩略图", thumbnail, "详情", pageUrl(link.getAttribute("href")), "发布时间", publishedAt);
    return true;
}

// 可单独传入保存的页面源码，返回成功输出的游戏数量。
export func printGames(String html) int32 {
    const cards = html.match(/<article\b[^>]*>[\s\S]*?<\/article>/gi) as Array;
    if (cards == null) {
        console.log("没有找到游戏卡片，请检查返回的页面内容。");
        return 0;
    }

    var int32 count = 0;
    for (var fragment in cards) {
        try {
            if (printGame(parseCard(fragment))) {
                count++;
            }
        } catch (error) {
            console.log("跳过无法解析的卡片", error.message);
        }
    }
    console.log("游戏数量", count);
    return count;
}

export func main() int32 {
    try {
        const response = http.get(PAGE_URL);
        if (!response.ok) {
            console.log("游戏列表请求失败", response.status, response.statusText);
            return 0;
        }
        return printGames(response.text);
    } catch (error) {
        console.log("读取游戏列表失败", error.message);
        return 0;
    }
}
