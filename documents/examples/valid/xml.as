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
