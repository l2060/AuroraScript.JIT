@module(SYNTAX);

// 尾逗号不增加参数个数，多个 case 值可以共用一个分支。
func statusText(code,) {
	switch (code) {
		case 200, 201: return "ok";
		case 404: return "missing";
		default: return "unknown";
	}
}

func checkScore(score) {
	try {
		if (score < 0) throw new Error("score must be nonnegative");
	} catch (err) {
		console.log("检查失败", err.message);
		throw;  // 交给调用者处理原异常
	}
}

export func testSyntax() {
	// 只在值为 null 时使用默认值。下标只递增一次。
	var scores = [null, 0, 30], index = 0;
	var first = scores[index++] ??= 12;
	var second = scores[index] ?? 10;
	console.log(first, second, index);  // 12, 0, 1

	var code = first === 12 && second !== "0" ? 200 : 404;
	console.log(statusText(code,));  // ok

	// 对象别名与剩余字段。跳过数组中间项，再交换首尾。
	const player = { name: "Ada", level: 3, scores: scores };
	var { name: nickname, ...data } = player;
	var [a, , b] = data.scores;
	[a, b] = [b, a];
	console.log(nickname, data.level, a, b);  // Ada, 3, 30, 12

	var total = 0;
	for (const score in scores) total += score;
	do {
		total++;
	} while (total < 45);
	console.log(total);  // 45

	// 省略条件时用 break 退出，两个下标同时向中间移动。
	for (var left = 0, right = scores.length - 1; ; left++, right--) {
		if (left >= right) break;
		console.log(scores[left], scores[right]);  // 12, 30
	}

	var flags = 1;
	flags |= 6;
	flags &= 3;
	flags ^= 1;
	flags <<= 3;
	flags >>= 1;
	flags >>>= 2;
	console.log(flags);  // 2

	try {
		checkScore(-1);
	} catch (err) {
		console.log("捕获原异常", err.message);
	}
	return total;
}
