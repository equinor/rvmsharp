namespace RvmSharp.XRSlicing.Tests;

using Geometry;
using NUnit.Framework;
using Pipeline;

/// <summary>Shells of a tag on one axis, end to end, and the heads that close them, are one vessel.</summary>
[TestFixture]
public class VesselEnvelopeTests
{
    private static readonly Vec3 X = new(1, 0, 0);

    [Test]
    public void Courses_AndHeads_OnOneAxis_AreOneVessel()
    {
        // head, two 2 m courses, head; 2 m across, along x
        var rounds = new List<(int Member, Vec3 Axis, Vec3 Centre, double Radius, double Half, bool Shell)>
        {
            (0, X, new Vec3(-0.25, 0, 0), 1.0, 0.25, false),
            (1, X, new Vec3(1.0, 0, 0), 1.0, 1.0, true),
            (2, -X, new Vec3(3.0, 0, 0), 1.0, 1.0, true),
            (3, X, new Vec3(4.25, 0, 0), 1.0, 0.25, false),
            // another vessel's course beside it, and a course of another radius on the same axis further on
            (4, X, new Vec3(1.0, 5.0, 0), 1.0, 1.0, true),
            (5, X, new Vec3(6.0, 0, 0), 0.5, 1.0, true),
        };

        var vessels = GroupStage.Vessels(rounds, 0.02).ToList();

        Assert.That(vessels, Has.Count.EqualTo(1));
        var vessel = vessels[0];
        Assert.That(vessel.Parts, Is.EquivalentTo(new[] { 0, 1, 2, 3 }));
        Assert.That(vessel.Size.Z, Is.EqualTo(5.0).Within(1e-9), "from the first head to the last");
        Assert.That(vessel.Centre.X, Is.EqualTo(2.0).Within(1e-9));
        // a point inside the second course, near the far head, is inside the vessel's unit cylinder
        var local = vessel.Inverse.Transform(new Vec3(4.3, 0.5, 0.0) - vessel.Centre);
        Assert.That(Math.Abs(local.Z), Is.LessThanOrEqualTo(0.5));
        Assert.That(Math.Sqrt(local.X * local.X + local.Y * local.Y), Is.LessThanOrEqualTo(0.5));
    }

    [Test]
    public void Gap_SplitsTheVessel_AndHeadsAloneAreNone()
    {
        var rounds = new List<(int Member, Vec3 Axis, Vec3 Centre, double Radius, double Half, bool Shell)>
        {
            (0, X, new Vec3(0, 0, 0), 1.0, 1.0, true),
            (1, X, new Vec3(3.0, 0, 0), 1.0, 1.0, true),
            (2, X, new Vec3(10.0, 0, 0), 1.0, 0.25, false),
            (3, X, new Vec3(10.5, 0, 0), 1.0, 0.25, false),
        };

        Assert.That(GroupStage.Vessels(rounds, 0.02), Is.Empty);
    }
}
