// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection.Metadata;
using System.Text;

namespace Headless.AppMap.Generator;

/// <summary>Writes one fact as one line for a reviewer.</summary>
internal static class FactText
{
    private const string _Member = "Member";

    /// <summary>
    /// What the fact is, its durable name, the class that declares it, and what it is about:
    /// <c>job "orders.sweep": Orders.Sweep</c>. A declaration in a member shows it as C# does:
    /// <c>committed topic "orders.placed": Orders.OrderTopics.Placed for Orders.OrderPlaced</c>.
    /// </summary>
    public static string Of(DeclaredFact fact)
    {
        var line = new StringBuilder(_LabelOf(fact));

        if (fact.Identity is not null)
        {
            line.Append(' ').Append(_Quote(fact.Identity));
        }

        line.Append(": ").Append(TypeText.Of(fact.Subject));

        if (fact.Others.FirstOrDefault(static other => other.Key is _Member).Value is string member)
        {
            line.Append('.').Append(_Escape(member));
        }

        if (fact.Related is not null)
        {
            line.Append(" for ").Append(_AboutOf(fact.Kind, fact.Related));
        }

        foreach (var (name, value) in fact.Others.Where(static other => other is not { Key: _Member, Value: string }))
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
            "request-handled" => "handles request, registered by hand",
            // Both state the open topic where only the running application knows the message.
            "message-subscribed" when _IsAnyTopic(fact.Subject) => "subscribes to any message, at run time",
            "message-subscribed" => "subscribes to message, at run time",
            "message-declared" when _IsAnyTopic(fact.Subject) => "configures any message",
            "message-declared" => "configures message",
            _ => fact.Kind.Replace('-', ' '),
        };

    private static bool _IsAnyTopic(TypeName subject) => subject.FullName is "Headless.Messaging.Topic`1";

    // Both state the closed interface, IRequestHandler<TRequest, TResponse> or IRespond<TRequest, TResponse>.
    private static string _AboutOf(string kind, TypeName related)
    {
        if (kind is not ("request-handler" or "responder") || !related.IsConstructedGenericType)
        {
            return TypeText.Of(related);
        }

        var types = related.GetGenericArguments().AsEnumerable();

        // Every request handler returns a result, so the line shows only the value inside it.
        if (kind is "request-handler")
        {
            types = types
                .Where(static type => type.FullName is not "Headless.Primitives.Result")
                .Select(static type =>
                    type.IsConstructedGenericType
                    && type.GetGenericTypeDefinition().FullName is "Headless.Primitives.Result`1"
                        ? type.GetGenericArguments()[0]
                        : type
                );
        }

        return string.Join(", returns ", types.Select(TypeText.Of));
    }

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

    // IsReadOnly is "is read only".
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
    private static string _Quote(string text) => $"\"{_Escape(text)}\"";

    private static string _Escape(string text)
    {
        var quoted = new StringBuilder();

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

        return quoted.ToString();
    }
}
