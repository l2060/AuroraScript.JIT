@global();

declare type Actor {
    var int32 hp;
    func hit(int32 damage) int32;
}

declare type Boss {
    var int32 hp;
    var int32 phase;
    func hit(int32 damage) int32;
}

/// Straight-alpha RGBA channels in [0, 255]. Packed values use 0xRRGGBBAA.
declare type Color {
    /// Creates a color from red, green, blue and optional alpha channels.
    constructor(uint8 r, uint8 g, uint8 b, uint8 a = 255);
    var uint8 a;
    var uint8 b;
    var uint8 g;
    var uint8 r;
    func clone() Color;
    /// Interpolates all four channels with a finite weight in [0, 1]. Half steps round up.
    func lerp(Color other, Number weight) Color;
    /// Returns uppercase #RRGGBBAA by default or #RRGGBB when includeAlpha is false.
    func toHex(Boolean includeAlpha = true) String;
    /// Packs the channels into an unsigned 0xRRGGBBAA value.
    func toRgba() uint32;
    func withAlpha(uint8 alpha) Color;
    static const Color BLACK;
    static const uint32 BLACK_RGBA = 0x000000FF;
    static const Color BLUE;
    static const uint32 BLUE_RGBA = 0x0000FFFF;
    static const Color CYAN;
    static const uint32 CYAN_RGBA = 0x00FFFFFF;
    static const String FORMAT = "RGBA";
    static const Color GREEN;
    static const uint32 GREEN_RGBA = 0x00FF00FF;
    static const Color MAGENTA;
    static const uint32 MAGENTA_RGBA = 0xFF00FFFF;
    static const Color RED;
    static const uint32 RED_RGBA = 0xFF0000FF;
    static const Color TRANSPARENT;
    static const uint32 TRANSPARENT_RGBA = 0x00000000;
    static const Color WHITE;
    static const uint32 WHITE_RGBA = 0xFFFFFFFF;
    static const Color YELLOW;
    static const uint32 YELLOW_RGBA = 0xFFFF00FF;
    /// Reads #RRGGBB or #RRGGBBAA.
    static func fromHex(String text) Color;
    /// Unpacks an unsigned 0xRRGGBBAA value.
    static func fromRgba(uint32 value) Color;
}

/// Reusable damage builder. Finish a hit before starting the next one.
declare type DamageChain {
    constructor();
    func armor(Number reduction) DamageChain;
    /// Starts a new hit and resets all modifiers.
    func begin(int32 source, int32 target, Number power) DamageChain;
    func crit(Number multiplier) DamageChain;
    func scale(Number factor) DamageChain;
    func submit(DamageSink sink) Number;
}

/// Receives the final damage of each hit in this battle.
declare type DamageSink {
    constructor();
    /// Applies one hit synchronously and returns the damage dealt.
    func submit(int32 source, int32 target, Number damage, Boolean critical) Number;
}

declare type Stats {
    static const Number PI = 3.141592653589793;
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
    static const Number DIMENSIONS = 2;
    static func from(Number x, Number y) Vec2;
    static func length(Number x, Number y) Number;
}
