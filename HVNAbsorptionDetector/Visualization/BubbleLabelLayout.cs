using System;
using System.Collections.Generic;

namespace HVNAbsorptionDetector.Visualization
{
    /// <summary>A bubble's size label: its box in screen pixels, and the trade size used to rank it.</summary>
    public readonly struct BubbleLabel
    {
        public BubbleLabel(float left, float top, float width, float height, double quantity)
        {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
            Quantity = quantity;
        }

        public float Left { get; }
        public float Top { get; }
        public float Width { get; }
        public float Height { get; }
        public double Quantity { get; }

        public bool Overlaps(in BubbleLabel other)
            => Left < other.Left + other.Width && other.Left < Left + Width
               && Top < other.Top + other.Height && other.Top < Top + Height;
    }

    /// <summary>
    /// Chooses which bubble size labels to draw so that no two overlap. Labels are drawn after every bubble, so a later
    /// bubble never covers an earlier one's number. When two labels would collide, the bigger trade keeps its label;
    /// equal sizes keep the one listed first. Pure: no drawing, so it is unit-tested.
    /// </summary>
    public static class BubbleLabelLayout
    {
        /// <summary>Indices into <paramref name="labels"/> of the labels to draw, biggest trade first.</summary>
        public static List<int> Choose(IReadOnlyList<BubbleLabel> labels)
        {
            if (labels == null) throw new ArgumentNullException(nameof(labels));

            var order = new int[labels.Count];
            for (int i = 0; i < order.Length; i++)
                order[i] = i;
            // Stable: bigger first, then original order.
            Array.Sort(order, (a, b) =>
            {
                int bySize = labels[b].Quantity.CompareTo(labels[a].Quantity);
                return bySize != 0 ? bySize : a.CompareTo(b);
            });

            var kept = new List<int>();
            foreach (int i in order)
            {
                bool clear = true;
                foreach (int k in kept)
                {
                    if (labels[i].Overlaps(labels[k]))
                    {
                        clear = false;
                        break;
                    }
                }

                if (clear)
                    kept.Add(i);
            }

            return kept;
        }
    }
}
