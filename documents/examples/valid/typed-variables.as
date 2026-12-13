@module(TYPED_VARIABLES);

var Number rate = 1.5;
const Array values = [1, 2, 3];

export func run() {
    var Number total = 0;
    for (var Number item in values) {
        total += item;
    }
    return total * rate;
}
