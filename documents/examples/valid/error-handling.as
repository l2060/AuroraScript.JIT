@module(TEST);

export func run(value) {
    try {
        var Number amount = value;
        return { accepted: true, amount: amount };
    } catch {
        return { accepted: false, amount: 0 };
    }
}
