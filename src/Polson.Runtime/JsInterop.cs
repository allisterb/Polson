// SPDX-License-Identifier: MIT
namespace Polson;

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

/// <summary>Normalises loosely-typed values arriving from the JavaScript sandbox, or from C# written in its place.</summary>
/// <remarks>
/// In <c>Polson.Runtime</c> and in the root namespace rather than in a drawing project, because both
/// surfaces need it: the raster toolkits take options objects, and the vector chart drawer reads the
/// same closed-form models onto a <c>SnapPaper</c>. C# resolves up the namespace chain, so every
/// <c>Polson.Drawing.*</c> file sees it without a using directive and no call site changed when it moved.
/// </remarks>
public static class JsInterop
{
    #region Methods
    /// <summary>
    /// Views a value as a non-generic dictionary, whatever shape it arrived in.
    /// <para>
    /// Models the toolkits return are <see cref="Dictionary{TKey, TValue}"/> and implement
    /// <see cref="IDictionary"/> directly. An object literal written in JavaScript, however, reaches .NET as a
    /// <c>System.Dynamic.ExpandoObject</c>, which implements only <see cref="IDictionary{TKey, TValue}"/>.
    /// A bare <c>as IDictionary</c> therefore yields <see langword="null"/> for every options object an agent
    /// passes — which silently degrades to default styling with no error rather than failing loudly.
    /// </para>
    /// <para>
    /// A C# anonymous object (<c>new { width = 2 }</c>) is read as the JavaScript literal it stands for; see
    /// <see cref="FromClr"/>.
    /// </para>
    /// </summary>
    public static IDictionary? AsDict(object? value)
    {
        switch (value)
        {
            case null:
                return null;

            case IDictionary dictionary:
                return dictionary;

            case IDictionary<string, object?> generic:
                var table = new Hashtable(generic.Count);
                foreach (var entry in generic) table[entry.Key] = entry.Value;
                return table;

            case var _ when IsAnonymous(value.GetType()):
                return AsDict(FromClr(value));

            default:
                return null;
        }
    }

    /// <summary>
    /// Converts a C# anonymous object to what the same object literal delivers from a script, so a C# caller of a
    /// toolkit takes exactly the path a script does.
    /// </summary>
    /// <remarks>
    /// Without it an anonymous object was not a dictionary, and its options were dropped without a word. Inside one:
    /// a nested anonymous object becomes an <see cref="ExpandoObject"/>, a sequence becomes <c>object[]</c> (bytes and dictionaries excepted),
    /// and a number becomes <see cref="double"/>, as JavaScript has no other. Member names are camelCased
    /// (<c>Width</c> → <c>width</c>), so a key that is data rather than an option name belongs in a dictionary.
    /// Any other value is returned as it is.
    /// </remarks>
    public static object? FromClr(object? value) =>
        value is not null && IsAnonymous(value.GetType()) ? Literal(value) : value;

    private static bool IsAnonymous(Type type) =>
        type.IsSealed && type.Name.Contains("AnonymousType", StringComparison.Ordinal)
            && type.IsDefined(typeof(CompilerGeneratedAttribute), false);

    private static ExpandoObject Literal(object value)
    {
        var literal = new ExpandoObject();
        IDictionary<string, object?> slots = literal;
        var known = members.GetOrAdd(value.GetType(), type => [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0)
            .Select(p => (JsonNamingPolicy.CamelCase.ConvertName(p.Name), p))]);
        foreach (var (key, property) in known) slots[key] = Element(property.GetValue(value));
        return literal;
    }

    private static object? Element(object? value) => value switch
    {
        null or string or bool or double => value,
        byte[] => value,
        sbyte or byte or short or ushort or int or uint or long or ulong or float or decimal => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture),
        _ when IsAnonymous(value.GetType()) => Literal(value),
        IDictionary or IDictionary<string, object?> => value,
        IEnumerable sequence => sequence.Cast<object?>().Select(Element).ToArray(),
        _ => value
    };
    #endregion

    #region Fields
    private static readonly ConcurrentDictionary<Type, (string Key, PropertyInfo Property)[]> members = new();
    #endregion
}
