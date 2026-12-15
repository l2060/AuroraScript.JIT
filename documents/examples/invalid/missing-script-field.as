@module(TEST);

type Point { Number x; Number y; }

export func run() Point {
    return new Point { x: 1 };
}
