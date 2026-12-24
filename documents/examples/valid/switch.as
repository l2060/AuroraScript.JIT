@module(TEST);

export func run() {
    var status = 202;
    switch (status) {
        case 200, 202: return "accepted";
        case 404: return "missing";
        default: return "unknown";
    }
}
