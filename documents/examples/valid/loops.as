@module(TEST);

export func run() {
    var total = 0;
    do { total++; } while (total < 2);
    for (const value in [3, 4]) total += value;
    for (var left = 0, right = 3; ; left++, right--) {
        if (left >= right) break;
        total += right - left;
    }
    return total;
}
