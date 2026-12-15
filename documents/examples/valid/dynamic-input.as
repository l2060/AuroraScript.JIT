@module(TEST);

type Point { Number x; Number y; }

native func lengthSquared(Point p) Number {
    return p.x * p.x + p.y * p.y;
}

export func run(raw) {
    if (raw == null) return null;
    var point = new Point { x: raw.x, y: raw.y };
    return lengthSquared(point);
}
