namespace MelodyBrain.Api.Engine;

public sealed record KMeansResult(int[] Assignments, sbyte[][] Centroids, int Clusters);

public static class KMeans
{
    public static KMeansResult Fit(IReadOnlyList<sbyte[]> vectors, int requestedClusters, int seed = 42, int maxIterations = 25)
    {
        if (vectors.Count == 0)
        {
            throw new ArgumentException("K-Means needs at least one vector.", nameof(vectors));
        }

        var k = Math.Clamp(requestedClusters, 1, vectors.Count);
        var points = vectors.Select(ToDouble).ToArray();
        var dimensions = points[0].Length;
        var random = new Random(seed);

        var centroids = new double[k][];
        centroids[0] = points[random.Next(points.Length)];
        var minDistances = Enumerable.Repeat(double.PositiveInfinity, points.Length).ToArray();
        for (var cluster = 1; cluster < k; cluster++)
        {
            var total = 0.0;
            for (var i = 0; i < points.Length; i++)
            {
                var distance = SquaredDistance(points[i], centroids[cluster - 1]);
                minDistances[i] = Math.Min(minDistances[i], distance);
                total += minDistances[i];
            }

            var target = random.NextDouble() * total;
            var chosen = Array.FindIndex(minDistances, distance =>
            {
                target -= distance;
                return target <= 0;
            });
            centroids[cluster] = points[chosen >= 0 ? chosen : random.Next(points.Length)];
        }

        var assignments = new int[points.Length];
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            var changed = false;
            for (var i = 0; i < points.Length; i++)
            {
                var best = 0;
                var bestDistance = double.PositiveInfinity;
                for (var cluster = 0; cluster < k; cluster++)
                {
                    var distance = SquaredDistance(points[i], centroids[cluster]);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = cluster;
                    }
                }
                if (assignments[i] != best)
                {
                    assignments[i] = best;
                    changed = true;
                }
            }

            var sums = new double[k][];
            var counts = new int[k];
            for (var cluster = 0; cluster < k; cluster++)
            {
                sums[cluster] = new double[dimensions];
            }
            for (var i = 0; i < points.Length; i++)
            {
                var cluster = assignments[i];
                counts[cluster]++;
                for (var d = 0; d < dimensions; d++)
                {
                    sums[cluster][d] += points[i][d];
                }
            }

            for (var cluster = 0; cluster < k; cluster++)
            {
                if (counts[cluster] == 0)
                {
                    var farthest = 0;
                    var farthestDistance = -1.0;
                    for (var i = 0; i < points.Length; i++)
                    {
                        var distance = SquaredDistance(points[i], centroids[assignments[i]]);
                        if (distance > farthestDistance)
                        {
                            farthestDistance = distance;
                            farthest = i;
                        }
                    }
                    centroids[cluster] = points[farthest];
                    continue;
                }
                for (var d = 0; d < dimensions; d++)
                {
                    centroids[cluster][d] = sums[cluster][d] / counts[cluster];
                }
            }

            if (!changed)
            {
                break;
            }
        }

        var quantized = centroids.Select(Quantize).ToArray();
        return new KMeansResult(assignments, quantized, k);
    }

    public static sbyte[] Centroid(IReadOnlyList<sbyte[]> vectors)
    {
        if (vectors.Count == 0)
        {
            throw new ArgumentException("A centroid needs at least one vector.", nameof(vectors));
        }
        var dimensions = vectors[0].Length;
        var sum = new double[dimensions];
        foreach (var vector in vectors)
        {
            if (vector.Length != dimensions)
            {
                throw new ArgumentException("All vectors must have the same dimensions.", nameof(vectors));
            }
            for (var i = 0; i < dimensions; i++)
            {
                sum[i] += vector[i];
            }
        }
        for (var i = 0; i < dimensions; i++)
        {
            sum[i] /= vectors.Count;
        }
        return Quantize(sum);
    }

    private static double[] ToDouble(sbyte[] vector) =>
        vector.Select(value => (double)value).ToArray();

    private static sbyte[] Quantize(double[] vector) =>
        vector.Select(value => (sbyte)Math.Clamp((int)Math.Round(value), -127, 127)).ToArray();

    private static double SquaredDistance(double[] left, double[] right)
    {
        var sum = 0.0;
        for (var i = 0; i < left.Length; i++)
        {
            var delta = left[i] - right[i];
            sum += delta * delta;
        }
        return sum;
    }

    public static double Norm(sbyte[] vector)
    {
        long sumSq = 0;
        for (var i = 0; i < vector.Length; i++)
        {
            int v = vector[i];
            sumSq += v * v;
        }
        return Math.Sqrt(sumSq);
    }

    public static double CosineWithPrecomputedLeftNorm(sbyte[] left, double leftNorm, sbyte[] right)
    {
        if (leftNorm == 0)
        {
            return 0;
        }
        long dot = 0;
        long rightNormSq = 0;
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            int lv = left[i];
            int rv = right[i];
            dot += lv * rv;
            rightNormSq += rv * rv;
        }
        if (rightNormSq == 0)
        {
            return 0;
        }
        if (left.Length > length)
        {
            return dot / (NormSlice(left, length) * Math.Sqrt(rightNormSq));
        }
        return dot / (leftNorm * Math.Sqrt(rightNormSq));
    }

    private static double NormSlice(sbyte[] vector, int length)
    {
        long sumSq = 0;
        for (var i = 0; i < length; i++)
        {
            int v = vector[i];
            sumSq += v * v;
        }
        return Math.Sqrt(sumSq);
    }

    public static double Cosine(sbyte[] left, sbyte[] right)
    {
        long dot = 0;
        long leftNormSq = 0;
        long rightNormSq = 0;
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            int lv = left[i];
            int rv = right[i];
            dot += lv * rv;
            leftNormSq += lv * lv;
            rightNormSq += rv * rv;
        }
        return leftNormSq == 0 || rightNormSq == 0 ? 0 : dot / Math.Sqrt((double)leftNormSq * rightNormSq);
    }
}
