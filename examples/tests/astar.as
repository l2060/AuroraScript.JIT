@module(ASTAR);
import fs from 'fs';

export const Number ASTAR_SQRT2 = 1.4142135623730951;
export const int32 ASTAR_MAX_SEARCH_ID = 2147483646;

export type Map {
	int32 width;
	int32 height;
	Int8Array data;
}

export type Point {
	int32 x;
	int32 y;
}

export type AStar {
	int32 width;
	int32 height;
	int32 size;
	float64 minCost;
	Boolean uniformCost;
	int32 searchId;
	int32 expanded;
	Int8Array walkable;
	Float64Array costs;
	Float64Array gScore;
	Int32Array parents;
	Int32Array opened;
	Int32Array closed;
	Int32Array heapNodes;
	Float64Array heapScores;
	Float64Array heapTies;
}

native func astarHeuristic(int32 x, int32 y, int32 goalX, int32 goalY, Boolean allowDiagonal, float64 minCost) float64 {
	const dx = Math.abs(x - goalX);
	const dy = Math.abs(y - goalY);

	if (allowDiagonal) {
		if (dx > dy) {
			return ((dx - dy) + ASTAR_SQRT2 * dy) * minCost;
		}

		return ((dy - dx) + ASTAR_SQRT2 * dx) * minCost;
	}

	return (dx + dy) * minCost;
}

// Order the open set by total cost, then remaining distance, then cell index.
native func astarHeapPush(Int32Array heapNodes, Float64Array heapScores, Float64Array heapTies, int32 slot, int32 node, float64 score, float64 tie) void {
	while (slot > 0) {
		const previous = slot - 1;
		const parent = (previous - previous % 2) / 2;

		const parentScore = heapScores[parent];
		const parentTie = heapTies[parent];
		const parentNode = heapNodes[parent];
		if (parentScore < score || (parentScore == score &&
			(parentTie < tie || (parentTie == tie && parentNode <= node)))) {
			break;
		}

		heapNodes[slot] = parentNode;
		heapScores[slot] = parentScore;
		heapTies[slot] = parentTie;
		slot = parent;
	}

	heapNodes[slot] = node;
	heapScores[slot] = score;
	heapTies[slot] = tie;
}

native func astarMapSize(int32 width, int32 height) int32 {
	if (width <= 0 || height <= 0) {
		throw "width and height must be positive";
	}
	return width * height;
}

export native func createAStar(Map map, Float64Array costs) AStar {
	if (map == null) {
		throw "map is required";
	}

	const width = map.width;
	const height = map.height;
	const size = astarMapSize(width, height);
	const data = map.data;
	if (data != null && data.length < size) {
		throw "map data does not cover the grid";
	}
	if (costs != null && costs.length < size) {
		throw "costs do not cover the grid";
	}

	// Own the buffers so editing a finder never mutates the input map.
	const walkable = new Int8Array(size);
	if (data == null) {
		walkable.fill(1);
	} else {
		for (var i = 0; i < size; i++) {
			if (data[i]) {
				walkable[i] = 1;
			}
		}
	}

	const moveCosts = new Float64Array(size);
	const uniformCost = costs == null;
	var minCost = 1;
	if (uniformCost) {
		moveCosts.fill(1);
	} else {
		minCost = Number.POSITIVE_INFINITY;
		for (var j = 0; j < size; j++) {
			var cellCost = costs[j];
			if (cellCost <= 0) {
				cellCost = 1;
			}
			moveCosts[j] = cellCost;
			if (cellCost < minCost) {
				minCost = cellCost;
			}
		}
	}

	return new AStar {
		width: width,
		height: height,
		size: size,
		minCost: minCost,
		uniformCost: uniformCost,
		searchId: 0,
		expanded: 0,
		walkable: walkable,
		costs: moveCosts,
		gScore: new Float64Array(size),
		parents: new Int32Array(size),
		opened: new Int32Array(size),
		closed: new Int32Array(size),
		heapNodes: new Int32Array(size),
		heapScores: new Float64Array(size),
		heapTies: new Float64Array(size)
	};
}

export func toIndex(AStar astar, int32 x, int32 y) int32 {
	if (astar == null || x < 0 || y < 0) {
		return -1;
	}

	const width = astar.width;
	if (x >= width || y >= astar.height) {
		return -1;
	}

	return y * width + x;
}

export func indexX(AStar astar, int32 index) int32 {
	return index % astar.width;
}

export func indexY(AStar astar, int32 index) int32 {
	return (int32)(index / astar.width);
}

export func setWalkable(AStar astar, int32 x, int32 y, Boolean canWalk) Boolean {
	const int32 index = toIndex(astar, x, y);
	if (index < 0) {
		return false;
	}

	if (canWalk) {
		astar.walkable[index] = 1;
	} else {
		astar.walkable[index] = 0;
	}

	return true;
}

export func setCost(AStar astar, int32 x, int32 y, Number cost) Boolean {
	const int32 index = toIndex(astar, x, y);
	if (index < 0 || cost <= 0) {
		return false;
	}

	astar.costs[index] = cost;
	astar.uniformCost = false;
	if (cost < astar.minCost) {
		astar.minCost = cost;
	}

	return true;
}

export func newPathBuffer(AStar astar) Array {
	return Array.withCapacity(astar.width + astar.height);
}

// Reuse outPath across searches. A zero result always leaves it empty.
export native func findPathInto(AStar astar, int32 startX, int32 startY, int32 goalX, int32 goalY, Array outPath, Boolean allowDiagonal, Boolean avoidCornerCut) int32 {
	if (astar == null) {
		throw "astar is required";
	}

	if (outPath == null) {
		throw "outPath is required";
	}

	outPath.length = 0;
	astar.expanded = 0;
	const width = astar.width;
	const height = astar.height;
	if (startX < 0 || startY < 0 || goalX < 0 || goalY < 0 ||
		startX >= width || goalX >= width || startY >= height || goalY >= height) {
		return 0;
	}

	const int32 start = startY * width + startX;
	const int32 goal = goalY * width + goalX;
	const walkable = astar.walkable;
	if (!walkable[start] || !walkable[goal]) {
		return 0;
	}
	if (start == goal) {
		outPath[0] = start;
		return 1;
	}

	// Search IDs avoid clearing the full grid on every search.
	const opened = astar.opened;
	const closed = astar.closed;
	var int32 searchId = astar.searchId;
	if (searchId >= ASTAR_MAX_SEARCH_ID) {
		opened.fill(0);
		closed.fill(0);
		searchId = 0;
	}
	searchId++;
	astar.searchId = searchId;

	// Keep packed buffers and scalar settings in locals throughout the hot loop.
	const costs = astar.costs;
	const gScore = astar.gScore;
	const parents = astar.parents;
	const heapNodes = astar.heapNodes;
	const heapScores = astar.heapScores;
	const heapTies = astar.heapTies;
	const minCost = astar.minCost;
	const uniformCost = astar.uniformCost;
	const lastX = width - 1;
	var int32 heapLength = 1;
	var int32 expanded = 0;
	const startH = astarHeuristic(startX, startY, goalX, goalY, allowDiagonal, minCost);

	gScore[start] = 0;
	parents[start] = -1;
	opened[start] = searchId;
	heapNodes[0] = start;
	heapScores[0] = startH;
	heapTies[0] = startH;

	while (heapLength > 0) {
		const current = heapNodes[0];
		heapLength--;
		if (heapLength > 0) {
			const lastNode = heapNodes[heapLength];
			const lastScore = heapScores[heapLength];
			const lastTie = heapTies[heapLength];
			var int32 sift = 0;

			// All nodes at and beyond floor(length / 2) are leaves.
			const firstLeaf = heapLength >> 1;
			while (sift < firstLeaf) {
				const left = (sift << 1) | 1; // 2 * sift + 1
				var best = left;
				var childScore = heapScores[left];
				var childTie = heapTies[left];
				var childNode = heapNodes[left];
				const int32 right = left + 1;
				if (right < heapLength) {
					const rightScore = heapScores[right];
					const rightTie = heapTies[right];
					const rightNode = heapNodes[right];
					if (rightScore < childScore || (rightScore == childScore &&
						(rightTie < childTie || (rightTie == childTie && rightNode < childNode)))) {
						best = right;
						childScore = rightScore;
						childTie = rightTie;
						childNode = rightNode;
					}
				}
				heapNodes[sift] = childNode;
				heapScores[sift] = childScore;
				heapTies[sift] = childTie;
				sift = best;
			}

			// The smaller child moved up at each level. Fill the final hole
			// with the last node, sifting it up by the same rule as insertion.
			astarHeapPush(heapNodes, heapScores, heapTies, sift, lastNode, lastScore, lastTie);
		}

		// A cheaper route can leave an older entry for the same cell in the heap.
		if (closed[current] == searchId) {
			continue;
		}

		closed[current] = searchId;
		expanded++;

		if (current == goal) {
			for (var node = goal; node >= 0; node = parents[node]) {
				outPath.push(node);
			}
			outPath.reverse();
			astar.expanded = expanded;
			return outPath.length;
		}

		const currentX = current % width;
		const currentY = (int32)(current / width);
		const baseG = gScore[current];

		// When crossing corners is forbidden, a blocked horizontal step
		// rules out that entire column of the 3 x 3 neighbourhood.
		var firstDx = -1;
		var lastDx = 1;
		if (currentX == 0 || (avoidCornerCut && !walkable[current - 1])) {
			firstDx = 0;
		}
		if (currentX == lastX || (avoidCornerCut && !walkable[current + 1])) {
			lastDx = 0;
		}

		for (var dy = -1; dy <= 1; dy++) {
			const int32 ny = currentY + dy;
			if (ny < 0 || ny >= height) {
				continue;
			}
			const int32 row = current + dy * width;
			if (avoidCornerCut && !walkable[row]) {
				continue;
			}

			for (var dx = firstDx; dx <= lastDx; dx++) {
				const int32 next = row + dx;
				if (closed[next] == searchId || !walkable[next]) {
					continue;
				}

				const diagonal = dy != 0 && dx != 0;
				if (diagonal && !allowDiagonal) {
					continue;
				}
				var cost = minCost;
				if (!uniformCost) {
					cost = costs[next];
				}
				if (diagonal) {
					cost *= ASTAR_SQRT2;
				}

				const g = baseG + cost;
				if (opened[next] == searchId && g >= gScore[next]) {
					continue;
				}
				const h = astarHeuristic(currentX + dx, ny, goalX, goalY, allowDiagonal, minCost);
				opened[next] = searchId;
				gScore[next] = g;
				parents[next] = current;
				astarHeapPush(heapNodes, heapScores, heapTies, heapLength, next, g + h, h);
				heapLength++;
			}
		}
	}

	astar.expanded = expanded;
	return 0;
}

export func findPathIndexes(AStar astar, int32 startX, int32 startY, int32 goalX, int32 goalY, Boolean allowDiagonal = true, Boolean avoidCornerCut = true) Array {
	const Array path = newPathBuffer(astar);
	findPathInto(astar, startX, startY, goalX, goalY, path, allowDiagonal, avoidCornerCut);
	return path;
}

export func findPath(AStar astar, int32 startX, int32 startY, int32 goalX, int32 goalY, Boolean allowDiagonal = true, Boolean avoidCornerCut = true) Array {
	const Array indexes = findPathIndexes(astar, startX, startY, goalX, goalY, allowDiagonal, avoidCornerCut);
	const count = indexes.length;
	const result = Array.withCapacity(count);
	const width = astar.width;

	for (var i = 0; i < count; i++) {
		const int32 index = indexes[i];
		const x = index % width;
		const y = (int32)(index / width);
		const Point point = new Point { x: x, y: y };
		result.push(point);
	}

	return result;
}

// examples

const int32 ASTAR_WALKABLE = 1;
const int32 ASTAR_BLOCKED = 0;

// Preserve the signed shifts so a given seed always produces the same map.
native func astarNextSeed(int32 seed) int32 {
	seed = seed ^ (seed << 13);
	seed = seed ^ (seed >> 17);
	return seed ^ (seed << 5);
}

export func makeMap(int32 w, int32 h, Number rate, int32 rngSeed) Map {
	const size = astarMapSize(w, h);
	const data = new Int8Array(size);
	var int32 state = rngSeed;
	for (var i = 0; i < size; i++) {
		state = astarNextSeed(state);
		const sample = Math.abs(state % 1000000) / 1000000;
		if (sample < rate) {
			data[i] = ASTAR_BLOCKED;
		} else {
			data[i] = ASTAR_WALKABLE;
		}
	}

	// Reserve a two-cell corridor along the top and right edges.
	for (var x = 0; x < w; x++) {
		data[x] = ASTAR_WALKABLE;
		if (h > 1) {
			data[w + x] = ASTAR_WALKABLE;
		}
	}
	for (var y = 0; y < h; y++) {
		const right = y * w + w - 1;
		data[right] = ASTAR_WALKABLE;
		if (w > 1) {
			data[right - 1] = ASTAR_WALKABLE;
		}
	}

	return new Map { width: w, height: h, data: data };
}

func loadExample() AStar {
	const input = TDoc.parse(fs.readText('map.tdoc'));
	const map = new Map { width: input.width, height: input.height, data: input.data };
	console.log("map loaded", map.width, map.height, "cells", map.data.length);
	console.time("create astar");
	const finder = createAStar(map, null);
	console.timeEnd("create astar");
	return finder;
}

const AStar exampleFinder = loadExample();
const Array examplePath = newPathBuffer(exampleFinder);

export func runExample() {
	const width = exampleFinder.width;
	const height = exampleFinder.height;
	const cells = exampleFinder.size;
	const int32 goalX = width - 1;
	const int32 goalY = height - 1;

	console.time("astar");
	const pathLength = findPathInto(exampleFinder, 0, 0, goalX, goalY, examplePath, true, true);
	console.timeEnd("astar");

	const expanded = exampleFinder.expanded;
	console.log("expanded =", expanded);
	console.log("path length =", pathLength);

	var first = null;
	var last = null;
	if (pathLength > 0) {
		first = examplePath[0];
		last = examplePath[pathLength - 1];
		console.log("first node =", first);
		console.log("last node =", last);
	}

	return {
		width: width,
		height: height,
		cells: cells,
		mapLength: exampleFinder.walkable.length,
		pathLength: pathLength,
		valid: pathLength > 0 && first == 0 && last == cells - 1,
		expanded: expanded,
		firstNode: first,
		lastNode: last,
		startX: 0,
		startY: 0,
		goalX: goalX,
		goalY: goalY
	};
}
