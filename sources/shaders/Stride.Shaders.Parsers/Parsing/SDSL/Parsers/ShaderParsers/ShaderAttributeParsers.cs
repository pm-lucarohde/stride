using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Parsing.SDSL.AST;


namespace Stride.Shaders.Parsing.SDSL;



public record struct ShaderAttributeListParser : IParser<ShaderAttributeList>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderAttributeList parsed, in ParseError? orError = null) where TScanner : struct, IScanner
    {
        var position = scanner.Position;

        if (
            Parsers.Repeat<TScanner, AttributeParser, ShaderAttribute>(
                ref scanner,
                new AttributeParser(),
                result,
                out var attributeList,
                1,
                true
            )
            && Parsers.Spaces0(ref scanner, result, out _)
        )
        {
            parsed = new ShaderAttributeList(attributeList, scanner[position..]);
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);

    }
    public static bool AttributeList<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderAttributeList parsed, in ParseError? orError = null) where TScanner : struct, IScanner
        => new ShaderAttributeListParser().Match(ref scanner, result, out parsed, orError);
    public static bool Attribute<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderAttribute parsed, in ParseError? orError = null) where TScanner : struct, IScanner
        => new AttributeParser().Match(ref scanner, result, out parsed, orError);
}

public record struct AttributeParser : IParser<ShaderAttribute>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderAttribute parsed, in ParseError? orError = null) where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Tokens.Char('[', ref scanner, advance: true))
        {
            Parsers.Spaces0(ref scanner, result, out _);
            var nameStart = scanner.Position;
            Identifier? identifier = null;
            if (Tokens.Literal("shader", ref scanner, advance: true) && !Tokens.LetterOrDigit(ref scanner) && !Tokens.Char('_', ref scanner))
                identifier = new Identifier("shader", scanner[nameStart..scanner.Position]);
            else
            {
                scanner.Position = nameStart;
                LiteralsParser.Identifier(ref scanner, result, out identifier);
            }
            if (identifier != null)
            {
                Parsers.Spaces0(ref scanner, result, out _);
                if (Tokens.Char('(', ref scanner, advance: true))
                {
                    Parsers.Spaces0(ref scanner, result, out _);
                    ParameterParsers.Values(ref scanner, result, out var values);
                    Parsers.Spaces0(ref scanner, result, out _);
                    if (Tokens.Char(')', ref scanner, advance: true) && Parsers.Spaces0(ref scanner, result, out _) && Tokens.Char(']', ref scanner, advance: true))
                    {
                        parsed = new AnyShaderAttribute(identifier, scanner[position..], values.Values);
                        return true;
                    }
                    else return Parsers.Exit(ref scanner, result, out parsed, position, new("Badly formatted attribute", scanner[position], scanner.Memory));
                }
                Parsers.Spaces0(ref scanner, result, out _);
                if (!Tokens.Char(']', ref scanner, advance: true))
                    return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0019, scanner[position], scanner.Memory));
                parsed = new AnyShaderAttribute(identifier, scanner[position..]);
                return true;
            }
            return Parsers.Exit(ref scanner, result, out parsed, position, orError);
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}
