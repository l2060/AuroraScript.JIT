@module(BUILTIN);

import fs from 'fs';
import http from 'http';
import constant from 'constant';


export func testFileSystem() {
	var text = (fs.readText('config.tdoc'));
	console.log(text);

	var i64 = tdoc Int64 9007199254740993L;
	console.log(i64, typeof i64, Env.ticks());

	var t = TDoc.parse(text);
	console.log(TDoc.stringify(t));
}

export func testHttpGet() {

	http.getAsync("https://www.baidu.com", (error, res) => {
			if (error != null) {
				console.log(error.message);
				return;
			}
			console.log(res.status);
		});
}

export func testNative() {
	var a = "Hello";
	var b = 123;
	var c = 123.45;
	var d = "123.45";
	var e = {a: 1, b: 2};


	var v = Stats.PI;
	var h = Stats.mean(c, d);
	var h2 = Stats.mean(c, b);

	var vh = Vec2.from(1234, 1234);


	var vec = new Vec2(1000, 2000);
	var vx = vec.x;
	vec.x++;
	vec.x += 65L;
	vec.x = Number(10086L); // x 是 Number，直接写入 int64 需要显式转换。

	var type = Vec2;
	console.log(typeof vec);


	return vec;
}


export func testNativeScript() {
	var t = constant.COMPLEX + 666;

	var n = 1000000;
	n++;
	n--;
	n += 15;
	n -= 15;
	++n;
	--n;
	var k = n % 5;
	var v = n << 5;
	var m = n >> 5;
}


export native func testPacketArray() void {
	packetArrayInit(null);
}

native func packetArrayInit(Float64Array array) void {
	if (!array) {
		array = new Float64Array(128);
	}
	packetArrayWork(array);
}

native func packetArrayWork(Float64Array array) void {
	if (array) {

		console.log(array);
	}

}
native func log(String text) void {
	console.log(text);


}

native func actionCallback(Action callback) void {
	callback("12345");
}

export native func testAction() void {
	actionCallback(log);
}


export native func testPath() void {
	var p1 = Path.of('media', 'input.mp4');
	var path = Path.of('a', 'b', 'c');
	path.append('data');
	path.append(p1);
	log(path.toString());
}