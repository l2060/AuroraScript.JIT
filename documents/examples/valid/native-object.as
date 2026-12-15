@module(TEST);

export func run() {
    const buffer = new StringBuffer();
    buffer.append('job');
    buffer.append('42');
    return buffer.stringAndRelease();
}
