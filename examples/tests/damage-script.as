@module(DAMAGE_SCRIPT);

// 字段保存本次命中的参数，每个步骤返回同一个强类型对象。
type ScriptHit {
    int32 sourceId;
    int32 targetId;
    Number damage;
    Boolean critical;
    func scale(Number factor) ScriptHit;
    func crit(Number multiplier) ScriptHit;
    func armor(Number reduction) ScriptHit;
    func submit(DamageSink sink) Number;
}

// 直接调用强类型入口，重置可选状态后再串接各个步骤。
native func begin(ScriptHit hit, int32 source, int32 target, Number power) ScriptHit {
    hit.sourceId = source;
    hit.targetId = target;
    hit.damage = power;
    hit.critical = false;
    return hit;
}

native func scale(ScriptHit hit, Number factor) ScriptHit {
    hit.damage *= factor;
    return hit;
}

native func crit(ScriptHit hit, Number multiplier) ScriptHit {
    hit.critical = true;
    return scale(hit, multiplier);
}

native func armor(ScriptHit hit, Number reduction) ScriptHit {
    hit.damage -= reduction;
    if (hit.damage < 0) hit.damage = 0;
    return hit;
}

// 只在提交时调用 CLR，传递数值快照。
native func submitHit(ScriptHit hit, DamageSink sink) Number {
    return sink.submit(hit.sourceId, hit.targetId, hit.damage, hit.critical);
}

// 脚本函数字段没有隐式接收者。每条链只创建一次闭包，绑定自己的 hit。
func createHit() ScriptHit {
    var ScriptHit hit = null;
    hit = new ScriptHit {
        sourceId: 0, targetId: 0, damage: 0, critical: false,
        scale: factor => scale(hit, factor),
        crit: multiplier => crit(hit, multiplier),
        armor: reduction => armor(hit, reduction),
        submit: sink => submitHit(hit, sink)
    };
    return hit;
}

// 每个脚本域复用一条链。需要交错组合时，为每条链分别调用 createHit()。
const ScriptHit cachedHit = createHit();

// 先暴击，再追加一次不带倍率的普通攻击。
export native func combo(DamageSink battle, int32 source, int32 target, Number power, int32 repeats) Number {
    const ScriptHit hit = cachedHit;
    var Number total = 0;
    for (var int32 i = 0; i < repeats; i++) {
        total += begin(hit, source, target, power)
            .scale(1.5)
            .crit(2)
            .armor(30)
            .submit(battle);

        total += begin(hit, source, target, power)
            .armor(20)
            .submit(battle);
    }
    return total;
}
