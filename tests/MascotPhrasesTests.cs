using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class MascotPhrasesTests
{
    [TestMethod]
    public void BundledCatalogProvidesTextForEveryScenario()
    {
        foreach (var scenario in Enum.GetValues<MascotScenario>())
            Assert.IsFalse(string.IsNullOrWhiteSpace(MascotPhrases.Pick(scenario)));
    }

    [TestMethod]
    public void IdlePhraseDiffersFromThePreviousPhrase()
    {
        var previous = MascotPhrases.Pick(MascotScenario.Idle);
        for (var i = 0; i < 100; i++)
        {
            var next = MascotPhrases.Pick(MascotScenario.Idle, previous);
            Assert.AreNotEqual(previous, next);
            previous = next;
        }
    }
}
