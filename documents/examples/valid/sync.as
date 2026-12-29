@module(TEST);

const gate = {};
var stock = 2;

export native func take(int32 wait = 0) Boolean {
    sync (gate, wait) {
        if (stock == 0) return false;
        stock--;
        return true;
    } failed {
        return false;
    }
}

export func run() {
    if (!take(-1)) return -1;
    sync (gate, 100) {
        stock += 2;
    } failed {
        return -1;
    }
    sync (gate) { return stock; }
}
