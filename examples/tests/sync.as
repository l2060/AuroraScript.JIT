@module(SYNC);

// 同一脚本域内，补货、取货和查询都用同一个库存对象加锁。
const stock = { count: 0 };

// 等到拿到锁再补货。离开代码块时自动释放锁。
export func restock() {
	sync (stock) {
		stock.count++;
	}
}

// 默认立即尝试取货。传 -1 一直等到拿到锁，传正整数最多等待指定毫秒数。
export native func tryTake(int32 wait=0) Boolean {
	sync (stock, wait) {
		if (stock.count == 0) return false;
		stock.count--;
		return true;  // 提前返回也会释放锁
	} failed {
		return false;
	}
}

// 默认最多等 100 毫秒。返回值 -1 表示超时，0 表示库存为空。
export func remaining(wait=100) {
	sync (stock, wait) {
		return stock.count;
	} failed {
		return -1;
	}
}

export func testSync() {
	restock();
	console.log("补货后库存", remaining());  // 1
	console.log("取货成功", tryTake());      // true
	const wait = -1;
	console.log("取货后库存", remaining(wait));  // 0，等到拿到锁再读
}
