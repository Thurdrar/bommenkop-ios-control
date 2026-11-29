using Tomlyn.Model;
using Tomlyn.Serialization;

namespace Bommenkop;

[TomlSerializable(typeof(TomlTable))]
internal partial class JarTomlContext : TomlSerializerContext { }
