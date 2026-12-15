@module(TEST);

type Point { Number x; Number y; }
type Sample { String label; Number y; Number x; }

func translate(Point point, Number offset) void {
    point.x += offset;
}

export func run() {
    var sample = new Sample { x:1, y:3, label:'A' };
    var alias = sample;
    translate(alias, 2);
    return [sample.x, sample.y, sample.label];
}
