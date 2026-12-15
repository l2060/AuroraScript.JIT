@module(TEST);

export func run() {
    const uint64 id = 9007199254740993UL;
    const uint64 next = id + 1UL;
    return next.toString();
}
