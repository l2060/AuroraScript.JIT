@module(BATTLE);

export native func strike(Actor target) int32 {
    if (target.combo == null) target.combo = 0;
    target.combo += 1;
    return target.hit(24);
}

export func pass(Actor target) { return target; }

export func combo(Actor target) {
    return target.combo;
}


func foo1(a, b) => a + b;
func foo2(Number a, Number b) => a + b;
func foo3(int32 a, int32 b) int32 => a + b;
