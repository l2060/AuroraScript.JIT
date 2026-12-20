@module(MAIN);

import scriptDamage from "./damage-script";
import nativeDamage from "./damage-native";

var Array _testCases = [];

export func main() {
	// 攻击者 7 对目标 42 发起一次两段连击。每种实现都向 CLR 提交 270 和 80。
	const battle = new DamageSink();
	const scriptTotal = scriptDamage.combo(battle, 7, 42, 100, 1);
	const nativeTotal = nativeDamage.combo(battle, 7, 42, 100, 1);
	console.log(`Script chain damage: ${scriptTotal}`);
	console.log(`NativeType chain damage: ${nativeTotal}`);

	var modules = global.modules;
	var moduleNames = Object.keys(modules);
	console.log('===============================================================');
	console.log('found modules: ', moduleNames.join(', '));
	console.log('===============================================================');
	for (var moduleName in moduleNames) {
		if (typeof modules[moduleName] == 'object' && modules[moduleName] != this) {
			var module = modules[moduleName];
			for (var propName in Object.keys(module)) {
				if (typeof module[propName] == 'function' && propName.startsWith('test')) {
					_testCases.push({ name: propName, method: module[propName] });
				}
			}
		}
	}
	console.log(_testCases);
	for (var _case in _testCases) {
		console.log("start Test Case", _case.name);
		_case.method();
	}
}
