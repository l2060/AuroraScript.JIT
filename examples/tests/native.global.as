@global();

declare type Stats {
    static const Number PI;
    static func array(Array value) Array;
    static func chat(String value, int32 piece) String;
    static func date(Date value) Date;
    static func echo(value);
    static func error(Error value) Error;
    static func function(value);
    static func hasEngine() Boolean;
    static func hashMap(HashMap value) HashMap;
    static func identity(Object value) Object;
    static func immutable(value);
    static func int8Array(Int8Array value) Int8Array;
    /// Returns the arithmetic mean of two numbers.
    /// @param a First value.
    /// @param b Second value.
    /// @returns The midpoint of the two values.
    static func mean(Number a, Number b) Number;
    static func nullValue(value);
    static func packed(value);
    static func path(Path value) Path;
    static func proxy(value);
    static func regex(Regex value) Regex;
    static func restAfter(Number first, ...values) Number;
    static func restCount(...values) Number;
    static func sameThis(Object other) Boolean;
    static func stringBuffer(StringBuffer value) StringBuffer;
    static func sumExact(Number a, Number b) Number;
}

declare type UserState {
    var int32 age;
    var String identity;
    var String name;
    var Number x;
    var Number y;
    func test(Number offset, String str) String;
}

/// Two-dimensional vector.
declare type Vec2 {
    /// Creates a vector from two coordinates.
    constructor(Number x, Number y);
    /// Horizontal coordinate.
    var Number x;
    /// Vertical coordinate.
    var Number y;
    /// Length of this vector.
    func length() Number;
    static const Number DIMENSIONS;
    static func from(Number x, Number y) Vec2;
    static func length(Number x, Number y) Number;
}
