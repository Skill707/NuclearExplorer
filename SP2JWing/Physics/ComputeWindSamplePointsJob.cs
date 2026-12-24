using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Assets.Scripts.Craft.Wings.Physics;

[BurstCompile]
internal struct ComputeWindSamplePointsJob : IJob
{
	[WriteOnly]
	public NativeArray<float3> QueryPositions;

	public NativeArray<SliceData> SliceData;

	public void Execute()
	{
		int i = 0;
		ref NativeArray<SliceData> sliceData = ref SliceData;
		float spanPosition = sliceData[sliceData.Length - 1].spanPosition;
		float num = spanPosition / (float)(QueryPositions.Length - 1);
		float num2 = 0f;
		for (int j = 1; j < SliceData.Length; j++)
		{
			SliceData sliceData2 = SliceData[j];
			if (sliceData2.spanPosition > num2)
			{
				SliceData sliceData3 = SliceData[j - 1];
				QueryPositions[i++] = math.lerp(sliceData3.quarterChordPos, sliceData2.quarterChordPos, math.unlerp(sliceData3.spanPosition, sliceData2.spanPosition, num2));
				num2 = (float)i * num;
				if (i >= QueryPositions.Length)
				{
					break;
				}
			}
		}
		for (; i < QueryPositions.Length; i++)
		{
			ref NativeArray<float3> queryPositions = ref QueryPositions;
			int index = i;
			ref NativeArray<SliceData> sliceData4 = ref SliceData;
			queryPositions[index] = sliceData4[sliceData4.Length - 1].quarterChordPos;
		}
		for (int k = 0; k < SliceData.Length; k++)
		{
			SliceData value = SliceData[k];
			float num3 = value.spanPosition / spanPosition * (float)(QueryPositions.Length - 1);
			int num4 = math.clamp((int)num3, 0, QueryPositions.Length - 2);
			float x = num3 - (float)num4;
			value.windSampleFirstIndex = num4;
			value.windSampleInterp = math.saturate(x);
			SliceData[k] = value;
		}
	}
}
