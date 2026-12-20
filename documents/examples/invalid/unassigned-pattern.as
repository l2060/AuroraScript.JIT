@module(TEST);

export func run(value) {
    if (value is Number n || n > 0) return 1;
    return 0;
}
