@module(TEST);

export func run() {
    const {points: scores, ...info} = {points: [3, 6, 9], bonus: 2};
    var [first, , last] = scores;
    [first, last] = [last, first];
    return first * 10 + last + info.bonus;
}
