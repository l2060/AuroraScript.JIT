@module(TEST);

export func run(message,) {
    try {
        try { throw new Error(message); }
        catch (error) {
            error = "handled";
            throw;
        }
    } catch (original) {
        return original.message;
    }
}
