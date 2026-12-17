@module(HOT_RELOAD);

export func patchFunc() {
	return "origin";
}


export func testHotPatch() {
	if (!ENABLE_HOT_RELOAD) {
		console.log("Skip script hot patch test: hot reload disabled");
		return true;
	}
	var newCode =
	|> export func patchFunc() {
	|> 	return "fixed";
	|> }
	;
	console.log("patchFunc result", patchFunc());
	HotPatch.incremental(newCode);
	console.log("patchFunc result", patchFunc());
}
