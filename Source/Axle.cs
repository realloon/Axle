using Verse;

namespace Axle;

[StaticConstructorOnStartup]
public class Axle
{
    static Axle()
    {
        Log.Message("hello, world!");
    }
}