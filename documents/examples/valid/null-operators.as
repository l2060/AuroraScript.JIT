@module(TEST);

export func run() {
    var values = [null, 0];
    var i = 0;
    var first = values[i++] ??= 12;
    var second = values[i] ?? 9;
    return first === 12 && second !== "0" ? first + second + i : -1;
}
