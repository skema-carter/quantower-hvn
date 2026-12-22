using System.Collections.Generic;
using HVNAbsorptionDetector.Visualization;
using Xunit;

namespace HVNAbsorptionDetector.Tests
{
    /// <summary>Bubble size labels never overlap; the bigger trade keeps its number (<see cref="BubbleLabelLayout"/>).</summary>
    public class BubbleLabelLayoutTests
    {
        private static BubbleLabel L(float x, float y, double qty) => new BubbleLabel(x, y, 14, 10, qty);

        [Fact]
        public void LabelsThatDoNotTouchAreAllKept()
        {
            var kept = BubbleLabelLayout.Choose(new List<BubbleLabel> { L(0, 0, 42), L(20, 0, 53), L(0, 20, 77) });
            Assert.Equal(new List<int> { 2, 1, 0 }, kept); // biggest first
        }

        [Fact]
        public void OverlappingLabelsKeepOnlyTheBiggerTrade()
        {
            // The 8:04 case: a 42 and a 53 drawn almost on top of each other.
            var kept = BubbleLabelLayout.Choose(new List<BubbleLabel> { L(100, 100, 42), L(103, 108, 53) });
            Assert.Equal(new List<int> { 1 }, kept);
        }

        [Fact]
        public void ASkippedLabelDoesNotBlockOthers()
        {
            // 95 overlaps 77, and 77 would overlap 60; 77 is skipped, so 60 (clear of 95) is kept.
            var kept = BubbleLabelLayout.Choose(new List<BubbleLabel> { L(0, 0, 95), L(10, 8, 77), L(20, 16, 60) });
            Assert.Equal(new List<int> { 0, 2 }, kept);
        }

        [Fact]
        public void EqualSizesKeepTheFirstListedAndTouchingEdgesDoNotCount()
        {
            Assert.Equal(new List<int> { 0 }, BubbleLabelLayout.Choose(new List<BubbleLabel> { L(0, 0, 50), L(5, 5, 50) }));
            // Edge to edge (x 0..14 and 14..28) is not an overlap.
            Assert.Equal(new List<int> { 0, 1 }, BubbleLabelLayout.Choose(new List<BubbleLabel> { L(0, 0, 50), L(14, 0, 40) }));
            Assert.Empty(BubbleLabelLayout.Choose(new List<BubbleLabel>()));
        }
    }
}
