@module(TEST);

export func run() {
    var flags = 1;
    flags |= 6;
    flags &= 3;
    flags ^= 1;
    flags <<= 3;
    flags >>= 1;
    flags >>>= 2;
    return flags;
}
