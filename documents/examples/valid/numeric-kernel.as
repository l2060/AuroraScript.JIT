@module(TEST);

native func sumSquares(int32 count) Number {
    var sum = 0;
    for (var i = 0; i < count; i++) {
        sum += i * i;
    }
    return sum;
}

export func run(int32 count) Number {
    if (count < 0) throw 'count must be non-negative';
    return sumSquares(count);
}
