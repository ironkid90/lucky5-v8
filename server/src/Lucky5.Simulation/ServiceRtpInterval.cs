internal readonly record struct ServiceRtpInterval(double? Estimate, double? HalfWidth, int? DegreesOfFreedom, double? CriticalValue)
{
    public double? Lower => Estimate - HalfWidth;
    public double? Upper => Estimate + HalfWidth;

    public static ServiceRtpInterval From(double[] values, int familySize)
    {
        if (values.Length == 0) return default;
        var mean = values.Average();
        var degrees = values.Length - 1;
        if (degrees == 0) return new(mean, null, degrees, null);
        var critical = Critical(degrees, familySize);
        var squares = values.Sum(value => Math.Pow(value - mean, 2));
        return new(mean, critical * Math.Sqrt(squares / degrees / values.Length), degrees, critical);
    }

    private static double Critical(int degrees, int familySize)
    {
        var probability = 1d - 0.05 / (2 * familySize);
        var low = 0d;
        var high = 1d;
        while (Cumulative(high, degrees) < probability) high *= 2;
        for (var i = 0; i < 55; i++)
        {
            var middle = (low + high) / 2;
            if (Cumulative(middle, degrees) < probability) low = middle;
            else high = middle;
        }
        return (low + high) / 2;
    }

    private static double Cumulative(double t, int degrees)
    {
        // t = sqrt(df) * tan(theta) transforms the positive half of the density
        // to cos(theta)^(df - 1). Integrate by parts in steps of two powers.
        var theta = Math.Atan(t / Math.Sqrt(degrees));
        var sine = Math.Sin(theta);
        var cosine = Math.Cos(theta);
        var power = degrees - 1;
        var integral = power % 2 == 0 ? theta : sine;
        var normalizer = power % 2 == 0 ? Math.PI / 2 : 1d;
        var cosineSquared = cosine * cosine;
        var cosinePower = power % 2 == 0 ? cosine : cosineSquared;
        for (var exponent = 2 + power % 2; exponent <= power; exponent += 2)
        {
            var factor = 1d - 1d / exponent;
            integral = sine * cosinePower / exponent + factor * integral;
            normalizer *= factor;
            cosinePower *= cosineSquared;
        }
        return 0.5 + 0.5 * integral / normalizer;
    }
}
