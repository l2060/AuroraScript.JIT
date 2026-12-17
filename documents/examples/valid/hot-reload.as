@module(TEST);

const RATE = 1.5;
var Number calls = 0;

export func run(Number amount) Number {
    calls += 1;
    return amount * RATE + calls;
}
