using Xunit.Sdk;

namespace TellTail.Ingest.Tests;

public class GrowthTests
{
    private static int sink;

    [Fact]
    public void Linear_work_passes()
    {
        Growth.AssertLinear("linear", text => sink += Linear(text), Text, 1024, 16384);
        Growth.AssertLinear("linear (from 4)", text => sink += Linear(text), Text, 4096, 16384);
    }

    [Fact]
    public void Superlinear_work_fails()
    {
        // 16 times the input takes 256 times as long: past twice linear (32) on every try. However much more of a sample's
        // runs the small input gets (its samples run about as long as the large one's), a run is compared with a run.
        var error = Assert.Throws<FailException>(() => Growth.AssertLinear("quadratic", text => sink += Quadratic(text), Text, 256, 4096));
        Assert.StartsWith("quadratic: 4096 characters took ", error.Message);
    }

    private static string Text(int length) => string.Create(length, 0, (chars, _) =>
    {
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)('a' + i % 7);
        }
    });

    private static int Linear(string text)
    {
        var sum = 0;
        foreach (var c in text)
        {
            sum += c;
        }

        return sum;
    }

    // What a matcher that reads the rest of the text again at each position does.
    private static int Quadratic(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            for (var j = i + 1; j < text.Length; j++)
            {
                if (text[i] == text[j])
                {
                    count++;
                }
            }
        }

        return count;
    }
}
