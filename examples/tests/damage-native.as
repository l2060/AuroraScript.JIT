@module(DAMAGE_NATIVE);

// 每个脚本域复用一个实例。并行或交错构建多次命中时，每条链需要独立实例。
const DamageChain cachedHit = new DamageChain();

// 先暴击，再追加一次不带倍率的普通攻击。每次 begin 都要重置上次的状态。
export native func combo(DamageSink battle, int32 source, int32 target, Number power, int32 repeats) Number {
    // 在循环前取得强类型局部变量，后续步骤返回 DamageChain，整条链可直接绑定 CLR 方法。
    const DamageChain hit = cachedHit;
    var Number total = 0;
    for (var i = 0; i < repeats; i++) {
        total += hit.begin(source, target, power)
            .scale(1.5)
            .crit(2)
            .armor(30)
            .submit(battle);

        total += hit.begin(source, target, power)
            .armor(20)
            .submit(battle);
    }
    return total;
}
