@module(TEST);

type Actor { Number hp; }

func damage(obj, amount) {
    if (obj is not Actor actor || actor.hp <= 0) return 0;
    if (amount is Number n && n > 0) {
        actor.hp -= n;
        return actor.hp;
    }
    return actor.hp;
}

export func run() {
    var hero = new Actor { hp: 10 };
    return [
        damage(hero, 3),
        damage(hero, "3"),
        damage({ hp: 10 }, 3),
        damage(null, 3),
        hero.hp
    ];
}
