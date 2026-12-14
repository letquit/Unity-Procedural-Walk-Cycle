using UnityEngine;

public sealed class SpiderDemoCamera : MonoBehaviour
{
    [SerializeField] Transform target;
    [SerializeField] Vector3 offset = new Vector3(5.2f, 4.6f, -1.6f);
    [SerializeField] Vector3 focus = new Vector3(0f, 0.4f, 0.65f);
    [SerializeField, Min(0.1f)] float smoothTime = 0.3f;

    Vector3 velocity;

    void LateUpdate()
    {
        if (target == null) return;
        Vector3 desiredPosition = target.position + target.rotation * offset;
        transform.position = Vector3.SmoothDamp(transform.position, desiredPosition, ref velocity, smoothTime);
        transform.LookAt(target.position + target.rotation * focus);
    }
}
