@module(TEST);

type Scratch { Float64Array values; int32 used; }

func fill(Scratch scratch, int32 count) Number {
    if (scratch == null || scratch.values == null || count < 1 || count > scratch.values.length) {
        throw 'invalid capacity';
    }
    const values = scratch.values;
    for (var i = 0; i < count; i++) {
        values[i] = i * 2;
    }
    scratch.used = count;
    return values[count - 1];
}

export func run() {
    const scratch = new Scratch { values: new Float64Array(8), used: 0 };
    const first = fill(scratch, 8);
    const second = fill(scratch, 2);
    return [first, second, scratch.used];
}
