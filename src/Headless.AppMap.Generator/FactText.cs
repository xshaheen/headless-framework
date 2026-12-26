// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection.Metadata;
using System.Text;

namespace Headless.AppMap.Generator;

/// <summary>Writes one fact as one line for a reviewer.</summary>
internal static class FactText
{
    /// <summary>
    /// What the fact is, its durable name, the class that declares it, and what it is about:
    /// <c>job "orders.sweep": Orders.Sweep</c>.
    /// </summary>
    public static string Of(DeclaredFact fact)
    {
        var line = new StringBuilder(_LabelOf(fact));

        if (fact.Identity is not null)
        {
            line.Append(' ').Append(_Quote(fact.Identity));
        }

        line.Append(": ").Append(TypeText.Of(fact.Subject));

        if (fact.Related is not null)
        {
            line.Append(" for ").Append(_AboutOf(fact.Kind, fact.Related));
        }

        foreach (var (name, value) in fact.Others)
        {
            line.Append(", ").Append(_ValueOf(_Words(name), value));
        }

        return line.ToString();
    }

    // A kind that has no words here is a line with the words of the kind, so a newer package needs no newer tool.
    private static string _LabelOf(DeclaredFact fact) =>
        fact.Kind switch
        {
            FactReader.ModuleAdded => "adds module",
            "request-sent" => "sends request",
            // Code that registers handlers in a way the build cannot follow states the open interface.
            "request-handled" when fact.Subject.FullName is "Headless.Mediator.IRequestHandler`2" =>
                "handles any request, registered by hand",
            "request-handled" => "handles request, registered by hand",
            _ => fact.Kind.Replace('-', ' '),
        };

    // Both state the closed interface, IRequestHandler<TRequest, TResponse> or IRespond<TRequest, TResponse>.
    private static string _AboutOf(string kind, TypeName related) =>
        kind is "request-handler" or "responder" && related.IsConstructedGenericType
            ? string.Join(", returns ", related.GetGenericArguments().Select(TypeText.Of))
            : TypeText.Of(related);

    private static string _ValueOf(string name, object value) =>
        value switch
        {
            true => name,
            false => "not " + name,
            string text => $"{name} {_Quote(text)}",
            TypeName type => $"{name} {TypeText.Of(type)}",
            IFormattable number => $"{name} {number.ToString(format: null, CultureInfo.InvariantCulture)}",
            _ => name,
        };

    // ConsumedElsewhere is "consumed elsewhere".
    private static string _Words(string name)
    {
        var words = new StringBuilder();

        foreach (var letter in name)
        {
            if (char.IsUpper(letter) && words.Length > 0)
            {
                words.Append(' ');
            }

            words.Append(char.ToLowerInvariant(letter));
        }

        return words.ToString();
    }

    // A name with a line break must not become two lines, and a reviewer must see a character that has no shape.
    private static string _Quote(string text)
    {
        var quoted = new StringBuilder("\"");

        foreach (var letter in text)
        {
            if (
                char.GetUnicodeCategory(letter)
                is UnicodeCategory.Control
                    or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator
            )
            {
                quoted.Append(CultureInfo.InvariantCulture, $"\\u{(int)letter:x4}");
            }
            else
            {
                quoted.Append(letter is '"' or '\\' ? "\\" : "").Append(letter);
            }
        }

        return quoted.Append('"').ToString();
    }
}
