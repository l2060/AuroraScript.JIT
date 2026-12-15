@module(TEST);

type Transform(Number value) Number;
type Job {
    Number input;
    func apply(Number value) Number;
    func complete() void;
}

native func doubleValue(Number value) Number {
    return value * 2;
}

func process(Array jobs) Number {
    var Number total = 0;
    for (var Job job in jobs) {
        if (job == null) {
            throw "job is required";
        }
        total += job.apply(job.input);
        job.complete();
    }
    return total;
}

export func run() {
    var completed = 0;
    const Transform transform = doubleValue;
    const Array jobs = [
        new Job { input: 3, apply: transform, complete: () => { completed++; } },
        new Job { input: 5, apply: transform, complete: () => { completed++; } }
    ];
    const total = process(jobs);
    return [total, completed];
}
