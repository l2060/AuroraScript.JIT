@module(TEST);

native func scaleInto(Float64Array input, Number factor, Float64Array output) int32 {
    if (input == null || output == null) {
        throw "input and output are required";
    }
    const count = input.length;
    if (output.length < count) {
        throw "output is too short";
    }
    for (var i = 0; i < count; i++) {
        output[i] = input[i] * factor;
    }
    return count;
}

export func run() {
    const input = new Float64Array(3);
    input[0] = 2;
    input[1] = 4;
    input[2] = 6;
    const output = new Float64Array(input.length);
    scaleInto(input, 1.5, output);
    const first = output[0];
    const count = scaleInto(input, 2, output);
    return [first, count, output[2]];
}
